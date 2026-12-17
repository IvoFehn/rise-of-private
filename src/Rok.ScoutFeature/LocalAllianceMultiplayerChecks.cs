using System.Collections;
using System.Globalization;
using Npgsql;
using Rok.Persistence;

// Two-session component checks for local-alliance-v1 (characters 1 and 2 both online, one
// LocalAllianceWire per game connection as in ScoutFeatureSocket). Intended for the multiplayer
// fixture clone (both Rathaus 10); writes only to the owned clone named by
// ROK_NATIVE_POSTGRES_CONNECTION. No native client and no game listener are involved.
// Covers: join with live alliance power, rank change, help on a real upgrade and research,
// alliance mail to all, kick, rejoin + quit. Alliance chat over LGIM: scripts/Test-LocalLgim.ps1.
public static class LocalAllianceMultiplayerChecks
{
    private const string Parent="rok_dgwt_7ef75904134f4c14a5c74f689ded7ef3";
    private const long P1=1_000_001,P2=1_000_002;

    public static void Run(string cataloguePath,string schemaPath)
    {
        var connection=Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION")??throw new InvalidDataException("Test clone connection required");
        if(new NpgsqlConnectionStringBuilder(connection).Database==Parent)throw new InvalidDataException("Refusing to write the protected parent database");
        static string Env(string name)=>Environment.GetEnvironmentVariable(name) is {Length:>0} v?v:throw new InvalidDataException("Missing "+name);
        var count=0;
        void Check(bool value,string why){if(!value)throw new InvalidDataException("Multiplayer alliance check failed: "+why);count++;Console.WriteLine("ok "+count+" "+why);}
        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object?[] values)
        {
            using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);
            foreach(var v in values)c.Parameters.AddWithValue(v??DBNull.Value);return c.ExecuteScalar();
        }
        long Long(string sql,params object?[] values)=>Convert.ToInt64(Sql(sql,values));

        var settings=LocalGameRules.Current?.Alliance;
        Check(settings is {Revision:"local-alliance-v1",HelpEnabled:true,PowerRefreshMs:>0} && settings.Ext is {Mail:true},"Config enables local-alliance-v1 with help, powerRefresh and alliance mail");
        var rules=LocalAllianceRules.LoadCatalogue(cataloguePath,settings!);
        Check(Long("SELECT level FROM buildings WHERE character_id=1 AND id='1'")>=4 && Long("SELECT level FROM buildings WHERE character_id=2 AND id='1'")>=4,
            "Both characters have the alliance button (Rathaus >= 4; multiplayer fixture: 10)");

        // Explicit, restored test balances (fixture, not a reward).
        var saved=new List<(long Character,string Kind,long Amount)>();
        using(var db=data.OpenConnection())using(var c=new NpgsqlCommand("SELECT character_id,kind,amount FROM resources WHERE character_id IN (1,2)",db))using(var r=c.ExecuteReader())
            while(r.Read())saved.Add((r.GetInt64(0),r.GetString(1),r.GetInt64(2)));
        foreach(var kind in new[]{"food","wood","stone","gold"})Sql("UPDATE resources SET amount=GREATEST(amount,50000000) WHERE character_id=1 AND kind=$1",kind);
        Sql("UPDATE resources SET amount=GREATEST(amount,5000) WHERE character_id=2 AND kind='gems'");

        var clock=new ManualClock(DateTimeOffset.UtcNow);
        // Recovered original inputs: real job stores for the help part (same switches as Test-LocalAlliance).
        var clientRoot=Env("ROK_RETAINED_CLIENT_ROOT");
        var input=Rok.ProtocolInputs.VerifiedNativeProtocolInput.Load(schemaPath,Env("ROK_PROTOCOL_RECOVERY_OBSERVATION"),clientRoot);
        var ruleInput=Rok.ProtocolInputs.VerifiedNativeRuleInput.Load(input,clientRoot,Env("ROK_CONSTRUCTION_CATALOG"),Env("ROK_GAME_RULES_PATH"),Env("ROK_BUILDING_RULES_PATH"));
        var recovered=new RecoveredNativeRules(ruleInput);
        var technique=NativeTechniqueResearch.FromConfiguration(Env("ROK_RECOVERY_RULE_EXTENSIONS"),ruleInput)??throw new InvalidDataException("Technique rules absent");
        using(var setup=new DurableTaskStore(connection))setup.Initialize(technique);
        using var upgrades=new Rok.CityUpgradeV286.CityUpgradeStore(connection,recovered.CityUpgrades,(_,_,_,_,_)=>{},clock);
        using var research=new ResearchTaskStore(connection,technique,clock);
        // Jobs left by an interrupted earlier run complete first (one build queue, one research slot).
        var start=clock.Now;clock.Now=start.AddDays(60);
        upgrades.AdvanceDue();using(var tasks=new DurableTaskStore(connection))tasks.AdvanceDue(clock.Now.ToUnixTimeMilliseconds());
        clock.Now=start;

        // Power seam: the host passes the live power store; here a test override per character (null = recorded peak).
        var powerOverride=new Dictionary<long,long>();
        using var store=new LocalAllianceStore(connection,rules,clock,(_,character)=>powerOverride.TryGetValue(character,out var p)?p:null);
        // Previous local alliances of this clone end (owned clone only, as Test-LocalAllianceExt).
        foreach(var row in new[]{"UPDATE local_alliance_help_requests SET closed_ms=$1 WHERE closed_ms IS NULL","DELETE FROM local_alliance_invites","DELETE FROM local_alliance_applications",
            "DELETE FROM local_alliance_members","UPDATE local_alliances SET disbanded_ms=$1 WHERE disbanded_ms IS NULL"})Sql(row,clock.Now.ToUnixTimeMilliseconds());
        var protocol=new VersionedProtocolAdapter(schemaPath);
        var verifier=new LocalAllianceComponentChecks.RequiredFields(schemaPath);
        // Two game connections: each has its own wire (and its own power watch) and event cursor.
        var wire=new Dictionary<long,LocalAllianceWire>{[1]=new(protocol,store),[2]=new(protocol,store)};
        var cursor=new Dictionary<long,long>{[1]=store.EventWatermark(1),[2]=store.EventWatermark(2)};
        LocalAllianceOnline.Enter(1);LocalAllianceOnline.Enter(2);
        try
        {
        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[]? bytes)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var at=0;bytes??=[];
            while(at<bytes.Length){if(!protocol.TryDecodeFrame(bytes.AsSpan(at),out var f,out var n))throw new InvalidDataException("frame");frames.Add(f!);at+=n;}
            foreach(var f in frames)verifier.Verify(protocol,f);
            return frames;
        }
        VersionedProtocolAdapter.GatewayFrame Req(string api,Dictionary<string,object?>? fields=null)=>new(protocol.ApiId(api),api,fields??new Dictionary<string,object?>());
        List<VersionedProtocolAdapter.GatewayFrame> Call(long character,string api,Dictionary<string,object?>? fields=null)=>Decode(wire[character].Reply(Req(api,fields),(character,character),null));
        int Code(List<VersionedProtocolAdapter.GatewayFrame> frames)=>frames.Last(f=>f.ApiName=="ApiCommAck").Fields!["Code"] is int c?c:-1;
        List<VersionedProtocolAdapter.GatewayFrame> Push(long character){var d=wire[character].Deliver(character,cursor[character]);cursor[character]=d.Cursor;return Decode(d.Bytes);}
        List<VersionedProtocolAdapter.GatewayFrame> Power(long character)=>Decode(wire[character].PowerCheck(character));
        static Dictionary<string,object?> D(object? v)=>(Dictionary<string,object?>)v!;
        static object?[] A(object? v)=>v is IEnumerable e?e.Cast<object?>().ToArray():[];
        bool Refresh(List<VersionedProtocolAdapter.GatewayFrame> frames,long alliance)=>frames is [{ApiName:"ApiAsLeaderTransferNtf"} f] &&
            (long)f.Fields!["FromPlayer"]! ==0 && (long)f.Fields!["ToPlayer"]! ==0 && (long)f.Fields!["AllianceId"]! ==alliance;

        // Alliance group conversation of the LGIM chat (local-lgim-v1): the server pushes CONV_UPDATE_PUSH
        // from these per-character changes (wire format checked in Test-LocalLgim.ps1, phase membership).
        using var lgim=new LocalLgimStore(connection,LocalGameRules.Current?.Lgim??throw new InvalidDataException("lgim section required"));
        var convCursor=lgim.ConvWatermark();
        string[] ConvChanges(){var list=lgim.ConvChanges(convCursor);if(list.Length>0)convCursor=list[^1].EventId;return list.Select(n=>n.Kind+":"+n.Character).ToArray();}

        // fix/player-info-alliance: castles of both characters in the shared world registry (owned clone).
        using var registry=new WorldObjectRegistry(connection);registry.Initialize();
        foreach(var c in new[]{1L,2L})if(registry.Get(WorldCharIds.Castle(c)) is null)registry.Create(WorldObjectKind.Castle,c,300+20*c,300,1f,"{}");
        long Revision(long c)=>registry.Get(WorldCharIds.Castle(c))!.Revision;
        var castleRevision=new Dictionary<long,long>{[1]=Revision(1),[2]=Revision(2)};
        bool Touched(long c){var now=Revision(c);var moved=now>castleRevision[c];castleRevision[c]=now;return moved;}

        // ---- B (character 2) founds an open alliance; both sessions online ----
        var created=Call(2,"ApiAsCreateReq",new(){["Name"]="MP Check",["Abbr"]="MPC",["Logo"]="3_25_7",["Lang"]=1,["Desc"]="mp",["Open"]=true,["Color"]=2});
        Check(created.Any(f=>f.ApiName=="ApiAsCreateAck"),"B creates an open alliance");
        Check(Touched(2) && !Touched(1),"Founding gives B's castle a new revision (-> ApiCastleUpdateNtf with AllianceId), A's unchanged");
        var alliance=store.AllianceOf(2);
        Push(1);Push(2);
        Check(ConvChanges().SequenceEqual(["lgim_conv_add:2"]),"Founding: group conversation added for B (LGIM convs_add)");
        Check(Power(2).Count==0 && Power(1).Count==0,"Power watch: first check of each session only sets the baseline");
        var power2=store.Player(2)!.Power;var power1=store.Player(1)!.Power;
        Check(power1>0 && power2>0,$"Both characters have power (A {power1}, B {power2})");

        // ---- A joins: B sees member + new alliance power live ----
        Check(Code(Call(1,"ApiAsApplyJoinReq",new(){["AllianceId"]=alliance}))==1 && store.AllianceOf(1)==alliance,"A joins the open alliance (2006 -> OK)");
        var pushB=Push(2);
        Check(pushB.Any(f=>f.ApiName=="ApiAsMemberJoinNtf" && (long)f.Fields!["AllianceId"]! ==alliance && A(f.Fields!["Members"]).Any(m=>(long)D(D(m)["Player"])["PlayerId"]! ==P1)),
            "B (online) gets ApiAsMemberJoinNtf with A");
        Check(Refresh(Power(2),alliance),"B gets the alliance power refresh (2012 FromPlayer=ToPlayer=0, own AllianceId)");
        Check(Power(2).Count==0,"No second refresh without a further power change");
        var listB=Call(2,"ApiAsMemberListReq");
        Check(listB is [{ApiName:"ApiAsMemberListAck"}] && Convert.ToInt64(listB[0].Fields!["Power"])==power1+power2 && A(listB[0].Fields!["Members"]).Length==2,
            $"B's forced member list carries the summed alliance power {power1+power2}");
        Check(Convert.ToInt64(Call(1,"ApiAsDetailInfoReq")[0].Fields!["Power"])==power1+power2 && Convert.ToInt32(Call(2,"ApiAsDetailInfoReq")[0].Fields!["MemberCnt"])==2,
            "Both see the same alliance power and 2 members in 2003");
        var pushA=Push(1);
        Check(pushA.Any(f=>f.ApiName=="ApiAsMemberJoinNtf") && pushA.Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==2),"A gets ApiAsMemberJoinNtf + chat groups (WORLD + AS)");
        Check(Power(1).Count==0,"Joining only sets A's baseline (the client loads the alliance itself)");
        Check(ConvChanges().SequenceEqual(["lgim_join:1"]),"Join: group conversation added for A (LGIM convs_add), B unchanged");
        Check(Touched(1) && !Touched(2),"Joining gives A's castle a new revision");

        // ---- fix/player-info-alliance: 110 for the other character answers with that character ----
        VersionedProtocolAdapter.GatewayFrame InfoReq(long id,long viewer)=>Req("ApiPlayerInfoReq",new(){["PlayerId"]=id,["GsId"]=1,["ViewerId"]=viewer});
        var foreign=Decode(wire[1].ForeignPlayerInfo(InfoReq(P2,P1),1,(_,_)=>new Rok.PowerV131.PowerSnapshot(10,20,30,40,500)));
        Check(foreign is [{ApiName:"ApiPlayerInfoAck"}] && (long)D(foreign[0].Fields!["Player"])["PlayerId"]! ==P2 &&
              (string)D(foreign[0].Fields!["Player"])["Name"]! ==store.Player(2)!.Name && (string)D(foreign[0].Fields!["Player"])["AllianceAbbr"]! =="MPC" &&
              (string)D(foreign[0].Fields!["Player"])["AllianceName"]! =="MP Check" && (long)D(foreign[0].Fields!["Alliance"])["Id"]! ==alliance &&
              (long)D(foreign[0].Fields!["Alliance"])["Owner"]! ==P2 && Convert.ToInt64(D(foreign[0].Fields!["Player"])["Power"])==100 &&
              Convert.ToInt64(D(foreign[0].Fields!["Power"])["HeroPower"])==40 && Convert.ToInt64(D(foreign[0].Fields!["Fight"])["PowerPeak"])==500,
            "A asks 110 for B (leader): only ApiPlayerInfoAck with B's id, name, alliance [MPC] and power");
        Check(wire[1].ForeignPlayerInfo(InfoReq(P1,P1),1) is null && wire[1].ForeignPlayerInfo(InfoReq(1_000_000+987_654_321,P1),1) is null,
            "Own id and unknown ids stay with the dispatcher's reply");

        // ---- power change of a member ----
        powerOverride[1]=power1+12_345;
        Check(Refresh(Power(2),alliance) && Refresh(Power(1),alliance),"A's power change refreshes both sessions");
        Check(Convert.ToInt64(Call(2,"ApiAsMemberListReq")[0].Fields!["Power"])==power1+12_345+power2,"Member list shows the changed sum");
        powerOverride.Remove(1);Power(1);Power(2);

        // ---- rank change: B promotes A to R4, A sees it live ----
        Check(Code(Call(2,"ApiAsChangeGradeReq",new(){["PlayerId"]=P1,["Grade"]=4,["AllianceId"]=alliance}))==1 && store.Member(1) is {Grade:4},"B (owner) promotes A to R4 (2056)");
        Check(Push(1).Any(f=>f.ApiName=="ApiAsMemberUpdateNtf" && (long)f.Fields!["PlayerId"]! ==P1 && Convert.ToInt32(f.Fields!["Grade"])==4 && (long)f.Fields!["AllianceId"]! ==alliance),
            "A gets ApiAsMemberUpdateNtf Grade 4 for itself");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberUpdateNtf" && (long)f.Fields!["PlayerId"]! ==P1),"B gets the same update");

        // ---- help: A upgrades a building, B helps, A's deadline shrinks ----
        Rok.CityUpgradeV286.CityUpgradeResult? up=null;var ids=new List<string>();
        using(var db=data.OpenConnection())using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=1 AND state=1 ORDER BY level,id",db))using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetString(0));
        foreach(var id in ids){var attempt=upgrades.Begin(1,1,id,false,false);if(attempt.Success){up=attempt;break;}}
        Check(up is {Success:true},"A starts a real city upgrade ("+up?.Job?.Building+" -> "+up?.Job?.ToLevel+")");
        var job=up!.Job!;var cityCursor=upgrades.Delivery(1,1,0,true).Cursor;
        var wireId=job.Building=="1"?"local-town-center":job.Building;
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=1,["Id"]=wireId,["Level"]=job.ToLevel}))==1,"A asks for help (2048)");
        var ownA=Push(1);
        Check(ownA.Any(f=>f.ApiName=="ApiAsHelpListNtf" && A(f.Fields!["List"]).Length==1) && ownA.Any(f=>f.ApiName=="ApiAsHelpProgressNtf"),"A gets own ApiAsHelpListNtf + ApiAsHelpProgressNtf (0/n)");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsHelpCanNtf" && f.Fields!["Can"] is true && Convert.ToInt32(f.Fields!["Cnt"])==1),"B gets ApiAsHelpCanNtf Cnt 1 live (help button)");
        var helpList=Call(2,"ApiAsHelpListReq");
        var item=D(A(helpList[0].Fields!["List"]).Single());
        Check((string)item["Id"]! ==wireId && (long)D(item["Player"])["PlayerId"]! ==P1,"B's help list (2043) shows A's request");
        var now=clock.GetUtcNow().ToUnixTimeMilliseconds();
        var expected=checked(job.Due-Math.Min(job.Due-now,Math.Max(rules.Settings.HelpMinimumSeconds*1000L,job.Duration*rules.Settings.HelpPercent/100)));
        var done=Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>(),["IsAuto"]=false});
        Check(done is [{ApiName:"ApiAsHelpDoAck"}] && A(done[0].Fields!.GetValueOrDefault("List")).Length==0,"B helps all (2045 -> ApiAsHelpDoAck, list empty)");
        var helpedA=Push(1);
        Check(helpedA.Any(f=>f.ApiName=="ApiAsHelpProgressNtf" && A(f.Fields!["Items"]).Any(i=>Convert.ToInt32(D(i)["HelpCnt"])==1)),"A gets ApiAsHelpProgressNtf 1/n live");
        Check(upgrades.Delivery(1,1,cityCursor).Jobs.Any(j=>j.Id==job.Id && j.Deadline==expected),"A's upgrade delivery carries the shortened deadline (-> ApiCompleteBuildingProgNtf EndTime)");
        clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(expected);
        Check(upgrades.AdvanceDue()==1 && Long("SELECT level FROM buildings WHERE character_id=1 AND id=$1",job.Building)==job.ToLevel,"Upgrade completes at the helped deadline");

        // Research help.
        Rok.Persistence.ResearchStartResult? started=null;
        foreach(var type in technique.Techniques!.Rows.Select(r=>r.Type).Distinct().Order())
        {
            if(Sql("SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=1 AND job_key=$1)","technique:"+type.ToString(CultureInfo.InvariantCulture)) is true)continue;
            var attempt=research.Start(1,1,type.ToString(CultureInfo.InvariantCulture));if(attempt.Success){started=attempt;break;}if(attempt.Code=="research_queue_full")break;
        }
        Check(started is {Success:true},"A starts a real research ("+started?.Research?.TechniqueId+")");
        var rjob=started!.Research!;
        Check(Code(Call(1,"ApiAsHelpRequestReq",new(){["Type"]=3,["Id"]=rjob.TechniqueId,["Level"]=rjob.ToLevel}))==1,"A asks for research help");
        Push(1);
        Check(Push(2).Any(f=>f.ApiName=="ApiAsHelpCanNtf" && Convert.ToInt32(f.Fields!["Cnt"])==1),"B sees the research help request live");
        now=clock.GetUtcNow().ToUnixTimeMilliseconds();
        var rexpected=checked(rjob.DueMs-Math.Min(rjob.DueMs-now,Math.Max(rules.Settings.HelpMinimumSeconds*1000L,rjob.CostMs*rules.Settings.HelpPercent/100)));
        Call(2,"ApiAsHelpDoReq",new(){["KeyList"]=new List<object?>{(string)D(A(Call(2,"ApiAsHelpListReq")[0].Fields!["List"]).Single())["Key"]!}});
        Check(Push(1).Any(f=>f.ApiName=="ApiTechniqueNodeNtf" && (string)f.Fields!["Id"]! ==rjob.TechniqueId && Convert.ToInt64(f.Fields!["LeftTime"])==rexpected-now),"A gets ApiTechniqueNodeNtf with the shortened LeftTime live");
        using(var tasks=new DurableTaskStore(connection))Check(tasks.AdvanceDue(rexpected)==1,"Research completes at the helped deadline");

        // ---- alliance mail to all (A is R4) ----
        var mailRules=LocalMailRules.Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"))??throw new InvalidDataException("mail section required");
        using(var mail=new LocalMailStore(connection,mailRules,LocalMailCatalogue.Load(cataloguePath),protocol.Encode))
        {
            var mailWire=new LocalMailWire(protocol,mail);
            LocalMailStore.AllianceResolver=store.MailTarget;
            try
            {
                var w1=mail.OutboxWatermark(1);var w2=mail.OutboxWatermark(2);
                var sent=Decode(mailWire.Handle(Req("ApiMailSendGroupReq",new(){["Receiver"]="alliance_"+alliance,["Title"]="MP Rundmail",["Body"]=mailWire.PlayerBody("Treffpunkt Flagge"),
                    ["SenderInfo"]="{}",["ReceiverInfo"]="{\"Name\":\"MP Check\",\"ShowIcon\":\"img_icon_AlliReport\",\"GroupMail\":true}"}),1).Bytes);
                Check(Code(sent)==1,"A (R4) sends 7924 to alliance_<id>");
                foreach(var (character,watermark) in new[]{(1L,w1),(2L,w2)})
                {
                    var events=mail.EventsAfter(character,watermark).Where(e=>e.Mail.Box=="AllianceBox" && e.Mail.Title=="MP Rundmail").ToArray();
                    Check(events.Length==1 && Decode(mailWire.Push(events[0])) is [{ApiName:"ApiMailNtf"}] && events[0].Mail.Type=="Player",$"Character {character} gets the alliance mail live (outbox -> ApiMailNtf, type Player)");
                }
                Check(mail.EventsAfter(1,w1).Count(e=>e.Mail.Box=="Sent" && e.Mail.Title=="MP Rundmail")==1 &&
                    mail.EventsAfter(2,w2).All(e=>e.Mail.Box!="Sent"),"Sender A also gets the Sent copy live; B does not");
            }
            finally{LocalMailStore.AllianceResolver=null;}
        }

        // ---- kick: B removes A ----
        Check(Code(Call(2,"ApiAsKickReq",new(){["PlayerId"]=P1,["AllianceId"]=alliance}))==1 && store.AllianceOf(1)==0,"B kicks A (2030)");
        var kicked=Push(1);
        Check(kicked.Any(f=>f.ApiName=="ApiAsMemberKickNtf" && (long)D(f.Fields!["Operator"])["PlayerId"]! ==P2) && kicked.Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==1),
            "A gets ApiAsMemberKickNtf + chat groups without AS");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberQuitNtf" && (long)f.Fields!["PlayerId"]! ==P1),"B gets ApiAsMemberQuitNtf");
        Check(Refresh(Power(2),alliance) && Power(1).Count==0,"B's alliance power refreshes after the kick; A (no alliance) gets none");
        Check(ConvChanges().SequenceEqual(["lgim_leave:1"]),"Kick: group conversation removed for A (LGIM convs_remove)");
        Check(Touched(1) && !Touched(2),"Kick gives A's castle a new revision (AllianceId back to 0)");
        var kickedInfo=Decode(wire[2].ForeignPlayerInfo(InfoReq(P1,P2),2));
        Check(kickedInfo is [{ApiName:"ApiPlayerInfoAck"} k] && !k.Fields!.ContainsKey("Alliance") && (string?)D(k.Fields!["Player"]).GetValueOrDefault("AllianceAbbr") is null or "",
            "110 for A after the kick: no alliance");

        // ---- rejoin and quit ----
        Check(Code(Call(1,"ApiAsApplyJoinReq",new(){["AllianceId"]=alliance}))==1,"A rejoins");
        Push(1);Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberJoinNtf") && Refresh(Power(2),alliance),"B sees the rejoin with power refresh");
        Power(1);
        Check(Code(Call(1,"ApiAsQuitReq",new(){["AllianceId"]=alliance}))==1 && store.AllianceOf(1)==0,"A quits (2005)");
        Check(Push(2).Any(f=>f.ApiName=="ApiAsMemberQuitNtf" && (long)f.Fields!["PlayerId"]! ==P1) && Refresh(Power(2),alliance),"B gets ApiAsMemberQuitNtf + power refresh");
        Check(Push(1).Any(f=>f.ApiName=="ApiChatGroupsNtf" && A(f.Fields!["Groups"]).Length==1),"A loses the AS chat group");
        Check(ConvChanges().SequenceEqual(["lgim_join:1","lgim_leave:1"]),"Rejoin/quit: group conversation added and removed for A");

        // ---- switch off: no refresh ----
        using(var offStore=new LocalAllianceStore(connection,LocalAllianceRules.LoadCatalogue(cataloguePath,settings! with{PowerRefreshMs=0}),clock))
        {
            var offWire=new LocalAllianceWire(protocol,offStore);
            Check(offWire.PowerRefresh(2) is null && offWire.PowerRefresh(2) is null,"powerRefresh disabled -> no refresh frame (previous behaviour)");
        }
        Check(Code(Call(2,"ApiAsDisbandReq",new(){["AllianceId"]=alliance}))==1 && store.Alliance(alliance) is null,"Test alliance disbanded");
        Check(ConvChanges().SequenceEqual(["lgim_conv_remove:2"]),"Disband: group conversation removed for B");
        Console.WriteLine($"LOCAL_ALLIANCE_MULTIPLAYER_CHECKS_PASSED={count}");
        }
        finally
        {
            LocalAllianceOnline.Leave(1);LocalAllianceOnline.Leave(2);
            foreach(var (character,kind,amount) in saved)Sql("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,amount);
        }
    }

    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
}
