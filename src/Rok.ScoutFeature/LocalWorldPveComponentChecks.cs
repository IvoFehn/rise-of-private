using Npgsql;
using Rok.Persistence;

// Real-database component checks for local-world-pve-v1 (worldPve: multiAttack, apPurchase), run inside
// LocalCombatComponentChecks (scripts/Test-LocalCombat.ps1) on its owned clone and its live march engine,
// so the shared barbarian battle runs through the same dispatch/arrival/tick path the client uses.
public static class LocalWorldPveComponentChecks
{
    public sealed record Context(VersionedProtocolAdapter Protocol,LocalMarchService Service,LocalMarchWire Wire,LocalCombatWire CombatWire,
        Func<long> Now,Action<long> SetTime,Func<string,object[],object?> Sql,Action<bool,string> Check,
        Func<string,Dictionary<string,object?>,VersionedProtocolAdapter.GatewayFrame> Req,
        Func<int,long,long,Dictionary<string,object?>> Attack,Action Drain,(double X,double Y) Castle1);

    private static List<(string Name,IReadOnlyDictionary<string,object?> Fields)> Decode(VersionedProtocolAdapter protocol,byte[] bytes)
    {
        var list=new List<(string,IReadOnlyDictionary<string,object?>)>();
        for(var offset=0;offset<bytes.Length;)
        {
            if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var frame,out var used) || frame is null || used<=0)throw new InvalidDataException("Undecodable world-pve frame");
            list.Add((frame.ApiName??"",frame.Fields??new Dictionary<string,object?>()));offset+=used;
        }
        return list;
    }

    public static void Run(Context c)
    {
        var s=LocalWorldPveSettings.Current;
        if(s is null){c.Check(true,"world-pve-off-nothing-to-check");return;}
        long N(object? v)=>Convert.ToInt64(v);
        long T1(long ch)=>c.Sql("SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",[ch]) as long? ?? 0;
        long Gems(long ch)=>c.Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",[ch]) as long? ?? 0;

        // ---- TEST AID testMidpointBarbarian (only when the checked rules carry it)
        if(s.TestMidpoint is { } tm)
        {
            c.Service.RefreshBarbarians(force:true);
            var mid=c.Service.LiveBarbarians().Where(b=>b.Origin=="test-midpoint").ToArray();
            c.Check(mid.Length==1 && mid[0].Level==tm.Level && mid[0].Units.Values.Sum()==mid[0].MaxUnits.Values.Sum() &&
                    mid[0].Units.Values.Sum()==(long)Math.Round(c.Service.Combat!.Barbarians[tm.Level].TotalUnits*tm.TroopFactor),
                    $"test-midpoint-barbarian-spawned units={mid.FirstOrDefault()?.Units.Values.Sum()} at {mid.FirstOrDefault()?.X},{mid.FirstOrDefault()?.Y}");
            c.Check(c.Service.RefreshBarbarians(force:true)>=0 && c.Service.LiveBarbarians().Count(b=>b.Origin=="test-midpoint")==1,"test-midpoint-barbarian-kept-single");
        }

        // ---- TEST AID eventBarbarians.testNear (only when the checked rules carry it)
        if(s.TestNear is { } tn)
        {
            c.Service.RefreshBarbarians(force:true);
            foreach(var ch in tn.Characters)
            {
                var near=c.Service.LiveBarbarians().Where(b=>b.Origin=="test-near:"+ch).ToArray();
                var cx=c.Sql("SELECT x FROM world_objects WHERE char_id=$1",[WorldCharIds.Castle(ch)]) is double x0?x0:double.NaN;
                var cy=c.Sql("SELECT y FROM world_objects WHERE char_id=$1",[WorldCharIds.Castle(ch)]) is double y0?y0:double.NaN;
                var dist=near.Length==1?WorldCastlePlacement.Distance(near[0].X,near[0].Y,cx,cy):double.NaN;
                c.Check(near.Length==1 && near[0].RowId==tn.Row && dist<=tn.Distance+13,
                    $"test-near-event-barbarian-next-to-{ch} n={near.Length} dist={dist:0.#} at client X:{(near.Length==1?LocalMarchService.ClientCoordinate(near[0].X):0)} Y:{(near.Length==1?LocalMarchService.ClientCoordinate(near[0].Y):0)}");
            }
            c.Service.RefreshBarbarians(force:true);
            c.Check(tn.Characters.All(ch=>c.Service.LiveBarbarians().Count(b=>b.Origin=="test-near:"+ch)==1),"test-near-event-barbarian-kept-single");
        }

        // ---- report statistics 419 + DyConst Report_Stat_Show
        if(s.ReportStats)
        {
            var battleId=c.Sql("SELECT id FROM local_combat_battles WHERE character_id=1 AND report_state='sent' ORDER BY id LIMIT 1",[]) as long?;
            c.Check(battleId is not null,"a-stored-barbarian-report-exists");
            // Exact client request (BattleReport.ls 36/2): Id = MailDatas.Id, GsId = MailDatas.GsId, Role = MailDatas.Role,
            // Identity = battle.Atk.attack_idt_key (key of Attacks), Viewer = own PlayerId; values taken from the report body.
            var body=System.Text.Json.Nodes.JsonNode.Parse(c.Service.BattleReportJson(c.Service.Battle(battleId!.Value)!).ToJsonString())!; // as the client decodes the mail body
            var key=body["Attacks"]!.AsObject().Single().Key;
            Dictionary<string,object?> ClientReq(long id)=>new(){["Id"]=id,["GsId"]=body["GsId"]!.GetValue<int>(),["Identity"]=key,["Viewer"]=1_000_001L,
                ["Role"]=body["Role"]!.GetValue<string>(),["Source"]=""};
            c.Check(body["Id"]!.GetValue<long>()==battleId.Value && key.StartsWith("npc_",StringComparison.Ordinal),"report-body-carries-id-for-419 key="+key);
            var legacy=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiReportL1StatReq",ClientReq(0)),1,1)).Single();
            c.Check(legacy.Name=="ApiReportAck","report-stat-419-old-report-without-id-found-by-identity");
            var stat=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiReportL1StatReq",ClientReq(battleId.Value)),1,1)).Single();
            var json=System.Text.Json.Nodes.JsonNode.Parse((byte[])stat.Fields["Data"]!)!;
            // Exactly as the client Lua reads it: SelfBattleStat[category Key] -> list -> map by Sid -> entry[column Key] for the
            // skill whose SkillId is in the report's HSS (skill_info); columns Cnt, Hurt, Heal, Shield, Rage (proto 0/3/5).
            long? Cell(string side,string sideHss,string column)
            {
                var hss=(body["SelfChar"]!["HSS"] as System.Text.Json.Nodes.JsonArray)??[];
                if(sideHss=="Ops")hss=(body["Attacks"]!.AsObject().Single().Value!["CIdt"]!["HSS"] as System.Text.Json.Nodes.JsonArray)??[];
                var ids=hss.Select(h=>h!["SkillId"]!.GetValue<long>()).ToHashSet();
                var byCategory=json[side]?["MainSkill"] as System.Text.Json.Nodes.JsonArray;
                var bySid=(byCategory??[]).Where(e=>e?["Sid"] is not null).ToDictionary(e=>e!["Sid"]!.GetValue<long>(),e=>e!);
                var hit=bySid.Keys.FirstOrDefault(ids.Contains);
                return hit==0?null:bySid[hit][column]?.GetValue<long>();
            }
            var selfKills=Cell("SelfBattleStat","Self","Hurt");var opsKills=Cell("OpsBattleStat","Ops","Hurt");
            c.Check(stat.Name=="ApiReportAck" && json["SelfBattleStat"] is System.Text.Json.Nodes.JsonObject && json["OpsBattleStat"] is System.Text.Json.Nodes.JsonObject &&
                    new[]{"MainSkill","AssitSkill","Talent","Equipment","WarBook"}.All(k=>json["SelfBattleStat"]![k] is System.Text.Json.Nodes.JsonArray) &&
                    selfKills==body["OOv"]!["Max"]!.GetValue<long>()-body["OOv"]!["Cnt"]!.GetValue<long>() && selfKills>0 &&
                    opsKills==body["SOv"]!["Dead"]!.GetValue<long>()+body["SOv"]!["BadHurt"]!.GetValue<long>() &&
                    Cell("SelfBattleStat","Self","Cnt") is long && Cell("SelfBattleStat","Self","Rage") is long && Cell("SelfBattleStat","Self","Heal") is long,
                    $"report-stat-419-client-indexing kills={selfKills}/{opsKills} "+json.ToJsonString());
            var foreign=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiReportL1StatReq",ClientReq(battleId.Value)),2,2)).Single();
            c.Check(foreign.Name=="ApiCommAck","report-stat-other-players-report-commack");
            var dy=Decode(c.Protocol,LocalWorldPveWire.MergeDyConst(c.Protocol,c.Protocol.Frame("ApiDyConstNtf",new Dictionary<string,object?>{["Consts"]=new object[]{new Dictionary<string,object?>{["K"]="auto_explore_ab",["V"]=1L}}}))).Single();
            var consts=((System.Collections.IEnumerable)dy.Fields["Consts"]!).Cast<IReadOnlyDictionary<string,object?>>().Select(k=>(string)k["K"]!).ToArray();
            c.Check(consts.SequenceEqual(["auto_explore_ab","Report_Stat_Show"]),"dyconst-merged-auto-explore-and-report-stat-show");
        }

        // ---- AP purchase 907 / cost notification 908
        if(s.ApPurchase is { } ap)
        {
            var info=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiPVEInfoReq",new()),1,1));
            var cost=info.SingleOrDefault(f=>f.Name=="ApiPveAPCostNtf").Fields;
            var day=(int)(c.Now()/86_400_000L);
            var freeUsed=Convert.ToInt64(c.Sql("SELECT count(*) FROM (SELECT 1 FROM local_world_pve_ap_buys WHERE character_id=1 AND utc_day=$1 AND free) x",[day]))>0;
            var bought=Convert.ToInt64(c.Sql("SELECT count(*) FROM local_world_pve_ap_buys WHERE character_id=1 AND utc_day=$1 AND NOT free",[day]));
            var expectedCost=Math.Min(ap.GemCostMax,ap.GemCostBase+ap.GemCostStep*bought);
            c.Check(cost is not null && N(cost["Cost"])==expectedCost && N(cost["Target"])==ap.GemAp && (cost.GetValueOrDefault("Free") is true)==!freeUsed &&
                    info.FindIndex(f=>f.Name=="ApiPveAPCostNtf")<info.FindIndex(f=>f.Name=="ApiCommAck"),"pve-info-8030-carries-ap-cost-908 cost="+expectedCost);
            if(!freeUsed)
            {
                var before=c.Service.PveInfo(1).Ap;
                var free=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiBuyPveAPReq",new(){["Free"]=true}),1,1));
                c.Check(free.Select(f=>f.Name).SequenceEqual(["ApiResourceNtf","ApiPVEInfoNtf","ApiPveAPCostNtf","ApiCommAck"]) && N(free[^1].Fields["Code"])==LocalMarchService.Ok &&
                        N(free[^1].Fields["Api"])==907,"free-ap-purchase-frames-resource-pveinfo-cost-commack");
                c.Check(Math.Abs(c.Service.PveInfo(1).Ap-(before+ap.FreeAp))<0.5 && Math.Abs(Convert.ToSingle(free[1].Fields["AP"])-(before+ap.FreeAp))<1 &&
                        free[2].Fields.GetValueOrDefault("Free") is not true,"free-ap-adds-"+ap.FreeAp+"-and-free-row-gone");
                var again=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiBuyPveAPReq",new(){["Free"]=true}),1,1));
                c.Check(N(again[^1].Fields["Code"])==LocalMarchService.Forbidden && again.All(f=>f.Name!="ApiPVEInfoNtf"),"second-free-purchase-same-day-refused-8");
            }
            var gems=Gems(1);var apBefore=c.Service.PveInfo(1).Ap;
            var buy=Decode(c.Protocol,c.CombatWire.Handle(c.Req("ApiBuyPveAPReq",new(){["Free"]=false}),1,1));
            if(gems>=expectedCost)
            {
                var res=buy.Single(f=>f.Name=="ApiResourceNtf").Fields["Res"] as System.Collections.IEnumerable;
                var gemNtf=res!.Cast<IReadOnlyDictionary<string,object?>>().Single(r=>N(r["Type"])==5);
                c.Check(N(buy[^1].Fields["Code"])==LocalMarchService.Ok && Gems(1)==gems-expectedCost && N(gemNtf["Value"])==gems-expectedCost &&
                        Math.Abs(c.Service.PveInfo(1).Ap-(apBefore+ap.GemAp))<0.5,"gem-ap-purchase-charges-"+expectedCost+"-adds-"+ap.GemAp);
                var next=buy.Single(f=>f.Name=="ApiPveAPCostNtf").Fields;
                c.Check(N(next["Cost"])==Math.Min(ap.GemCostMax,expectedCost+ap.GemCostStep),"gem-cost-rises-by-step");
            }
            else c.Check(N(buy[^1].Fields["Code"])==LocalMarchService.Forbidden && Gems(1)==gems,"gem-ap-purchase-without-gems-refused");
            c.Check(Convert.ToInt64(c.Sql("SELECT count(*) FROM local_world_pve_ap_buys WHERE character_id=1 AND (gems>0)=(NOT free)",[]))==
                    Convert.ToInt64(c.Sql("SELECT count(*) FROM local_world_pve_ap_buys WHERE character_id=1",[])),"ap-purchases-booked-free-without-gems");
            // Full AP again for the shared-battle check below.
            c.Sql("UPDATE local_combat_players SET ap=1500,ap_ms=$1 WHERE character_id IN (1,2)",[c.Now()]);
        }

        // ---- multiAttack: two attackers on one barbarian share its remaining troops
        if(s.MultiAttack)
        {
            c.Sql("UPDATE local_combat_players SET ap=1500,ap_ms=$1 WHERE character_id IN (1,2)",[c.Now()]);
            var bar=c.Service.SpawnBarbarianAt(c.Castle1.X,c.Castle1.Y+70,1);
            var kills1=Convert.ToInt64(c.Sql("SELECT kills FROM local_combat_players WHERE character_id=1",[]));
            var kills2=Convert.ToInt64(c.Sql("SELECT coalesce((SELECT kills FROM local_combat_players WHERE character_id=2),0)",[]));
            VersionedProtocolAdapter.GatewayFrame Send(long ch)=>c.Req("ApiDispatchTroopReq",c.Attack(14,Math.Max(1,Math.Min(400,T1(ch))),bar.Id));
            // Travel time of character 1 (castle next to the barbarian): dispatch, read the leg, recall at once (AP refunded).
            Decode(c.Protocol,c.Wire.Handle(Send(1),1,1,2).Bytes!);
            var probe=c.Service.Active(1).Single(m=>m.TargetId==bar.Id);var travel1=probe.LegEndMs-c.Now();
            Decode(c.Protocol,c.Wire.Handle(c.Req("ApiReceiveTroopReq",new(){["TroopId"]=probe.Id}),1,1,2).Bytes!);
            for(var i=0;i<600 && c.Service.Active(1).Any(m=>m.Id==probe.Id);i++){c.SetTime(c.Now()+1000);c.Service.Advance();c.Drain();}
            // Character 2 marches first; character 1 leaves so that both arrive within the same second.
            var a2=Decode(c.Protocol,c.Wire.Handle(Send(2),2,2,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
            var m2=c.Service.Active(2).Single(m=>m.TargetId==bar.Id);
            if(m2.LegEndMs-travel1>c.Now()){c.SetTime(m2.LegEndMs-travel1);c.Service.Advance();c.Drain();}
            var a1=Decode(c.Protocol,c.Wire.Handle(Send(1),1,1,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
            c.Check(N(a1["Code"])==1 && N(a2["Code"])==1 && !c.Service.Active(1).Any(m=>m.Id==probe.Id),"two-attackers-dispatched-on-one-barbarian codes="+N(a1["Code"])+"/"+N(a2["Code"]));
            var m1=c.Service.Active(1).Single(m=>m.TargetId==bar.Id);
            c.SetTime(Math.Max(m1.LegEndMs,m2.LegEndMs));c.Service.Advance();c.Drain();
            var b1=c.Service.BattlesOf(m1.Id).Last();var b2=c.Service.BattlesOf(m2.Id).Last();
            c.Check(b1.BarbarianId==bar.Id && b2.BarbarianId==bar.Id && b1.State is "fighting" or "won" && b2.State is "fighting" or "won","both-battles-on-the-same-barbarian "+b1.State+"/"+b2.State);
            var maxUnits=bar.MaxUnits.Values.Sum();var sharedSeen=false;
            for(var i=0;i<600 && c.Service.BattlesOf(m1.Id).Concat(c.Service.BattlesOf(m2.Id)).Any(b=>b.State=="fighting");i++)
            {
                var now=c.Now()+1000;c.SetTime(now);c.Service.Advance();c.Drain();
                var mid=c.Service.GetBarbarian(bar.Id)!;
                if(mid.State=="fighting")
                {
                    var f1=c.Service.BattlesOf(m1.Id).Last();var f2=c.Service.BattlesOf(m2.Id).Last();
                    // The shared pool: the barbarian row holds what neither battle has killed yet.
                    if(f1.State=="fighting" && f2.State=="fighting" && !sharedSeen && f1.Ticks>0 && f2.Ticks>0)
                        {c.Check(mid.Units.Values.Sum()<=Math.Min(f1.BarUnits.Values.Sum(),f2.BarUnits.Values.Sum()) && mid.Units.Values.Sum()<maxUnits,"shared-remaining-troops-in-barbarian-row");sharedSeen=true;}
                }
            }
            var e1=c.Service.BattlesOf(m1.Id).Last();var e2=c.Service.BattlesOf(m2.Id).Last();
            var endBar=c.Service.GetBarbarian(bar.Id)!;
            if(endBar.State=="dead")
            {
                c.Check(e1.State=="won" && e2.State=="won","shared-kill-both-attackers-win");
                c.Check(Convert.ToInt64(c.Sql("SELECT kills FROM local_combat_players WHERE character_id=1",[]))==kills1+1 &&
                        Convert.ToInt64(c.Sql("SELECT kills FROM local_combat_players WHERE character_id=2",[]))==kills2+1,"kill-counted-for-both-attackers");
            }
            else c.Check(e1.State!="won" && e2.State!="won" && endBar.State=="alive" && endBar.MarchId is null &&
                         endBar.Units.Values.Sum()==endBar.MaxUnits.Values.Sum(),"both-attackers-failed-barbarian-recovers-after-the-last "+e1.State+"/"+e2.State);
            var killedSum=e1.BarStart.Values.Sum()-e1.BarUnits.Values.Sum();
            c.Check(sharedSeen && e1.Ticks>0 && e2.Ticks>0 && killedSum>0,$"shared-battle-ticked ticks={e1.Ticks}/{e2.Ticks} killed={killedSum}");
            for(var i=0;i<200 && (c.Service.Active(1).Any(m=>m.Id==m1.Id) || c.Service.Active(2).Any(m=>m.Id==m2.Id));i++){c.SetTime(c.Now()+10_000);c.Service.Advance();c.Drain();}
            c.Check(!c.Service.Active(1).Any(m=>m.Id==m1.Id) && !c.Service.Active(2).Any(m=>m.Id==m2.Id),"both-attackers-home");
        }
        // ---- event barbarians (thieves, barbarian_Barbarian Type 12): own BType, own spawn, not in the barbarian search
        if(s.EventBarbarians is { } ev)
        {
            var live=c.Service.LiveBarbarians();
            c.Check(live.Count(b=>b.Origin=="event:1000001")==ev.PerCastle && live.Where(b=>b.Origin.StartsWith("event",StringComparison.Ordinal)).All(b=>ev.Rows.Contains(b.RowId)),
                    "event-barbarians-spawned-near-castle perCastle="+ev.PerCastle);
            var thief=c.Service.SpawnEventBarbarianAt(c.Castle1.X-70,c.Castle1.Y,ev.Rows[0]);
            var sq=c.Service.BarbarianSquare(thief,c.Now());
            var npc=(IReadOnlyDictionary<string,object?>)sq["NpcInfo"]!;
            c.Check(N(npc["NpcType"])==ev.Rows[0] && N(npc["BType"])==c.Service.Combat!.BTypeOf(ev.Rows[0]) && N(npc["BType"])!=LocalCombatRules.NpcBar,"event-barbarian-square-btype-of-row");
            c.Check(c.Service.SearchBarbarians(1,thief.Level).All(b=>b.Id!=thief.Id),"event-barbarian-not-in-ordinary-search");
            var ch=T1(1)>=T1(2)?1L:2L;
            c.Sql("UPDATE local_combat_players SET ap=1500,ap_ms=$1 WHERE character_id IN (1,2)",[c.Now()]);
            var atk=Decode(c.Protocol,c.Wire.Handle(c.Req("ApiDispatchTroopReq",c.Attack(14,Math.Max(1,Math.Min(300,T1(ch))),thief.Id)),ch,ch,2).Bytes!).Single(f=>f.Name=="ApiDispatchTroopAck").Fields;
            c.Check(N(atk["Code"])==1,"event-barbarian-attackable-directly code="+N(atk["Code"])+" level="+thief.Level+" bar="+c.Service.PveInfo(ch).BarLevel+" t1="+T1(ch));
            var m=c.Service.Active(ch).Single(x=>x.TargetId==thief.Id);
            c.SetTime(m.LegEndMs);c.Service.Advance();c.Drain();
            for(var i=0;i<600 && c.Service.BattlesOf(m.Id).Any(b=>b.State=="fighting");i++){c.SetTime(c.Now()+1000);c.Service.Advance();c.Drain();}
            var done=c.Service.BattlesOf(m.Id).Last();
            c.Check(done.State is "won" or "lost" or "retreated" && done.BarbarianRow==ev.Rows[0],"event-barbarian-battle-ends state="+done.State);
            for(var i=0;i<200 && c.Service.Active(ch).Any(x=>x.Id==m.Id);i++){c.SetTime(c.Now()+10_000);c.Service.Advance();c.Drain();}
            if(done.State=="won")c.Check(c.Service.BattlesOf(m.Id).Last().RewardState is "granted" or "skipped","event-barbarian-reward-settled "+c.Service.BattlesOf(m.Id).Last().RewardState);
        }

    }
}
