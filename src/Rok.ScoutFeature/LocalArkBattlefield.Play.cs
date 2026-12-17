using System.Collections;

// local-ark-battlefield-v2 (docs/local-rules/ark-of-osiris.md, "Schlachtfeld v2"): playing the battlefield.
// Client contract 1.1.12.20 (AsBattleFieldHandler / WorldMgr / WorldMapHandler / WorldObjRune / UIObjectGVGHUD):
//  - marches: wrapped 1012 DispatchTroopReq{Heros,Units,Dst,TargetId,Tag} -> DispatchTroopAck{Code,Square,Dst} (WorldMgr p119/0 reads Dst
//    before Code); 1007 MoveReq -> MoveAck{Dst,Troops}; 1009 MoveStopReq -> MoveStopNtf + CommAck; 1014 ReceiveTroopReq -> CommAck;
//    1010/1050 path previews; 1137 capacity; 1197 StrongholdDetailReq -> 1198 MapStrongholdDetail. Own troops: 1005 PlayerTroopIndexNtf.
//  - map objects: 1023 SquareUpdateNtf, 1026 FortressUpdateNtf (Char.AllianceId = owner), 1022 CharDisappearNtf, 1058 RuneUpdateNtf.
//  - points: 3106 AsBattleWorldScoreNtf{V1AllianceId,V1Score,V2AllianceId,V2Score,...}; GVGHUD.UpdateScore reads the score of the blue
//    and the red alliance id of the room (AsBattleFieldHandler.GetAllianceScore).
//  - battle state and fighters: 3108 AsBattleStateNtf{State,StateEndTime}, 3110 AsBattleMapInfoNtf{MemberList[{Pos,PlayerId,AllianceId}],
//    EndTime,State,StateEndTime} (HUD fighter counts BluePlayerNum/RedPlayerNum). AsBattleFieldMgr.CheckAllowInBattleOperation only
//    refuses marches in AsBattleStatePrepare.
//  - the Ark: a MapRune with RuneCategory 3 (RUNE_TYPE_AS_BATTLE_FLAG, prefab CoffinOfOsiris) on the Altar of Osiris (building type 34,
//    AsBattleFieldData.IsAltarOfOsiris); 3111 AsBattleFlagUpdateNtf{Disappeared,Char,SimpleSquare}: Char = the rune at the altar
//    (IsFlagAtAltar: distance < 1) or, once picked up (IsFlagPicked: Char not a rune and SimpleSquare set), the carrying march.
// Own rules (values in arkOfOsiris.battlefield): a march walks a straight line at marchSpeed units/s; at a building of the own side it
// garrisons, at a neutral or foreign building it occupies after the building's occupation time (alliancebattle_occupy_time, else
// occupySeconds), then garrisons; foreign garrisons there go home. Points: FirstAlliance once for the first occupation of a building,
// PerAlliance per minute held (alliancebattle_stronghold), arkPointsPerMinute while carrying the Ark. The Ark appears on the altar
// arkAppearMinutes after the slot start; a march sent to it picks it up and keeps it until recalled (then it returns to the altar).
// Bot side (red is the bot): from botFirstMinutes on, every botEveryMinutes it takes the next neutral building of its half (nearest to
// the red start) at once. No fights, no losses, no city changes. Result at slot end: the higher score wins (tie: blue).
public sealed partial class LocalArkBattlefield
{
    public const int MarchLimit=5;
    private int AltarIndex=>Array.FindIndex(rules.Strongholds,s=>!s.Occupiable);
    private (double X,double Y) AltarPos=>AltarIndex>=0?(rules.Strongholds[AltarIndex].X,rules.Strongholds[AltarIndex].Y):(rules.MapSize/2.0,rules.MapSize/2.0);

    // ---------------------------------------------------------------- time
    private void StartTicks(LocalInstance instance,LocalArkRun run)
    {
        LocalInstanceTimers.After(instance,TimeSpan.FromSeconds(S.TickSeconds),async()=>
        {
            List<(long? To,byte[] Bytes)> due;var now=store.NowMs;var ended=false;string? scoreLine=null;
            lock(instance.Gate)
            {
                due=Advance(instance,run,now);due.Add((null,Score(run)));
                if(now-run.ScoreLogMs>=60_000 && now<instance.EndMs)
                {
                    run.ScoreLogMs=now;
                    scoreLine=$"Ark battlefield score: blue {(int)Math.Round(run.BlueScore)} (Ark {(int)Math.Round(run.BlueArkScore)}), red {(int)Math.Round(run.RedScore)} (Ark {(int)Math.Round(run.RedArkScore)}), "+
                        $"Ark {ArkWhere(run)}";
                }
                // After the end no more score pushes: the result pages take the fighters back home without 3014 (VIEW_NONE).
                if(run.Ended)due.Clear();
                ended=EndIfDue(instance,run,now,due);
            }
            if(scoreLine is not null)Log?.Invoke(scoreLine);
            Fanout(instance,run,due,null);
            FlushReports(run); // local-ark-battlefield-v4 battle report mails
            if(ended)AfterEnd(run,now);
            if(instances.Get(instance.Session) is not null && store.NowMs<instance.EndMs+60_000)StartTicks(instance,run);
            await Task.CompletedTask;
        },e=>Log?.Invoke("Ark battlefield tick failed: "+e.GetType().Name));
    }
    // local-ark-battlefield-v3: the original end (AsBattleRecordNtf 3118 + AsBattleReportNtf 3119 -> GVGHUD opens GVGFinishBG +
    // GVGVictory/GVGDefeat -> GVGMVPPopUp -> GVGDataPopUp -> GVGPersonalMedalPopUp -> ExitBattleField VIEW_NONE, back to the home
    // kingdom) for everyone on the map, at the first tick or request after the slot end. Caller holds instance.Gate.
    private bool EndIfDue(LocalInstance instance,LocalArkRun run,long now,List<(long? To,byte[] Bytes)> output)
    {
        if(run.Ended || now<instance.EndMs)return false;
        Advance(instance,run,instance.EndMs);
        run.Ended=true;
        // local-ark-records-v1: one personal record per fighter on the battlefield (personal data page 7523/7524).
        var blueWins=run.BlueScore>=run.RedScore;
        var mvp=Mvp(run);
        run.Records=run.Seats.Select(x=>new LocalArkStore.Record(run.Match.Cycle,run.Match.Slot,x.Key,AllianceOf(run,x.Value.Blue),x.Value.Blue?run.Match.BlueIdx:run.Match.RedIdx,
            x.Value.Blue==blueWins,PersonalValue(run,x.Key,"BuildingScore")+PersonalValue(run,x.Key,"FlagScore"),run.Fight.GetValueOrDefault(x.Key).Kills,
            run.Fight.GetValueOrDefault(x.Key).Wounded,PersonalValue(run,x.Key,"FlagScore"),x.Key==mvp,instance.EndMs)).ToArray();
        foreach(var c in run.OnMap.Where(run.Seats.ContainsKey)){output.Add((c,EndFrames(run,c)));run.Reported.Add(c);}
        return true;
    }
    // Outside instance.Gate: log, then the result, rewards and reward mails right away (instead of at the next 3100 of any member).
    private void AfterEnd(LocalArkRun run,long now)
    {
        Log?.Invoke($"Ark battlefield end: slot {run.Match.Slot}, blue {(int)Math.Round(run.BlueScore)} : red {(int)Math.Round(run.RedScore)}, "+
            $"{(run.BlueScore>=run.RedScore?"blue":"red")} wins, result page pushed to {run.Reported.Count} fighter(s) on the map");
        try{store.Advance(now);Log?.Invoke("Ark battlefield end: result booked, reward mails sent");}
        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
        {Log?.Invoke("Ark battlefield end: result booking failed: "+error.GetType().Name);}
        try{store.AddRecords(run.Records);Log?.Invoke($"Ark battlefield end: {run.Records.Length} personal record(s) stored");}
        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException)
        {Log?.Invoke("Ark battlefield end: personal records failed: "+error.GetType().Name);}
    }
    private string ArkWhere(LocalArkRun run)=>run.ArkState switch
    {
        0=>"not yet",1=>"on the altar",2=>"carried by march "+run.ArkCarrier,
        3 when run.ArkBuilding>=0=>$"in {rules.Strongholds[run.ArkBuilding].Id} ({(run.Owner[run.ArkBuilding]==run.Match.Blue?"blue":"red")})",_=>"?"
    };
    private void Fanout(LocalInstance instance,LocalArkRun run,List<(long? To,byte[] Bytes)> frames,long? except)
    {
        if(frames.Count==0)return;
        long[] onMap;lock(instance.Gate)onMap=run.OnMap.ToArray();
        foreach(var c in onMap)
        {
            if(c==except)continue;
            var bytes=frames.Where(f=>f.To is null || f.To==c).SelectMany(f=>f.Bytes).ToArray();
            if(bytes.Length>0)_=LocalInstanceTimers.Send(c,transport.Wrap(instance.Session,bytes));
        }
    }
    // Everything due until now (capped at the slot end), in time order; points accrue between the events.
    private List<(long? To,byte[] Bytes)> Advance(LocalInstance instance,LocalArkRun run,long now)
    {
        var output=new List<(long? To,byte[] Bytes)>();
        var until=Math.Min(now,instance.EndMs);
        if(until<run.ScoreMs)return output;
        var bot=BotTargets(run);
        for(var guard=0;guard<10_000;guard++)
        {
            long t=long.MaxValue;var kind=0;LocalArkFieldMarch? due=null;
            if(run.ArkState==0){var at=instance.StartMs+S.ArkAppearMinutes*60_000L;if(at<t){t=at;kind=1;}}
            if(run.BotDone<bot.Length){var at=instance.StartMs+(S.BotFirstMinutes+(long)run.BotDone*S.BotEveryMinutes)*60_000L;if(at<t){t=at;kind=2;}}
            if(BotRetakeDue(run) is long retake && retake<t){t=retake;kind=5;}
            if(BotAttackDue(instance,run) is long attack && attack<t){t=attack;kind=7;}
            foreach(var m in run.Marches.Values.OrderBy(m=>m.Id))
            {
                if(m.Moving && m.EndMs<t){t=m.EndMs;kind=3;due=m;}
                else if(m.State=="occupying" && m.OccupyEndMs<t){t=m.OccupyEndMs;kind=4;due=m;}
                else if(m.State=="fighting" && m.FightEndMs<t){t=m.FightEndMs;kind=6;due=m;}
            }
            if(t>until){Accrue(run,until);break;}
            Accrue(run,Math.Max(t,run.ScoreMs));
            switch(kind)
            {
                case 1:ArkAppear(instance,run,output);break;
                case 2:BotStep(instance,run,bot[run.BotDone++],output);break;
                case 3:Arrive(instance,run,due!,t,output);break;
                case 4:Occupied(instance,run,due!,t,output);break;
                case 5:
                    // local-ark-battlefield-v4: with fights the retake is a bot attack on the Ark building (it may lose).
                    if(FightsOn)BotAttack(instance,run,run.ArkBuilding,t,output,"Ark retake");else BotTakesArk(instance,run,t,output);
                    break;
                case 6:EndFight(instance,run,due!,t,output);break;
                case 7:run.BotAttacks++;BotAttack(instance,run,BotAttackTarget(run),t,output,"attack "+run.BotAttacks);break;
            }
        }
        return output;
    }
    private void Accrue(LocalArkRun run,long t)
    {
        var minutes=(t-run.ScoreMs)/60_000.0;
        if(minutes<=0)return;
        for(var i=0;i<rules.Strongholds.Length;i++)
        {
            if(run.Owner[i]==0)continue;
            var points=rules.Strongholds[i].PerMinute*minutes;
            if(run.Owner[i]==run.Match.Blue)run.BlueScore+=points;
            else if(run.Owner[i]==run.Match.Red)run.RedScore+=points;
            // Personal building points (result page, own rule): the first garrison of the owning side in that building.
            var index=i;
            if(run.Marches.Values.Where(m=>m.TargetIndex==index && m.State=="garrison" && m.Alliance==run.Owner[index]).OrderBy(m=>m.Id).FirstOrDefault() is { } holder)
                AddPersonal(run,holder.Character,points,0,0);
        }
        // The Ark scores while it stands in a building (for that building's owner), not while it is carried.
        if(run.ArkState==3 && run.ArkBuilding>=0)
        {
            var owner=run.Owner[run.ArkBuilding];var points=S.ArkPointsPerMinute*minutes;
            if(owner==run.Match.Blue){run.BlueScore+=points;run.BlueArkScore+=points;}
            else if(owner==run.Match.Red){run.RedScore+=points;run.RedArkScore+=points;}
            if(run.ArkHolder>0)AddPersonal(run,run.ArkHolder,0,points,0);
        }
        run.ScoreMs=t;
    }
    // Result of a pairing from the battlefield points (LocalArkStore.ResolveDue); null when nobody entered (power rule then).
    public (int Blue,int Red)? FieldScore(LocalArkMatch m)
    {
        if(RunOf(m) is not { } r || r.Run.Seats.IsEmpty)return null;
        var (instance,run)=r;
        lock(instance.Gate){Advance(instance,run,instance.EndMs);return((int)Math.Round(run.BlueScore),(int)Math.Round(run.RedScore));}
    }
    public (int Blue,int Red)? LiveScore(LocalArkMatch m,long now)
    {
        if(RunOf(m) is not { } r || r.Run.Seats.IsEmpty)return null;
        var (instance,run)=r;
        lock(instance.Gate){Advance(instance,run,now);return((int)Math.Round(run.BlueScore),(int)Math.Round(run.RedScore));}
    }

    // ---------------------------------------------------------------- events
    private int[] BotTargets(LocalArkRun run)
    {
        if(run.Match.Red>=0)return [];
        double D((double X,double Y) a,LocalArkStronghold s)=>Math.Sqrt((a.X-s.X)*(a.X-s.X)+(a.Y-s.Y)*(a.Y-s.Y));
        return rules.Strongholds.Select((s,i)=>(s,i)).Where(p=>p.s.Occupiable && D(rules.Red,p.s)<D(rules.Blue,p.s))
            .OrderBy(p=>D(rules.Red,p.s)).Select(p=>p.i).ToArray();
    }
    private void BotStep(LocalInstance instance,LocalArkRun run,int index,List<(long? To,byte[] Bytes)> output)
    {
        if(run.Owner[index]!=0 || run.Marches.Values.Any(m=>m.TargetIndex==index && m.State is "occupying" or "garrison"))return;
        Take(run,index,false);
        BotGarrison(run,index); // local-ark-battlefield-v4: the building holds a bot garrison
        Log?.Invoke($"Ark battlefield bot occupies {rules.Strongholds[index].Id}");
        output.Add((null,FortressUpdate(instance,run,index)));
    }
    private void Take(LocalArkRun run,int index,bool blue,long character=0)
    {
        run.Owner[index]=AllianceOf(run,blue);
        if(character>0)AddPersonal(run,character,0,0,1);
        if(!run.Taken[index])
        {
            run.Taken[index]=true;
            if(blue)run.BlueScore+=rules.Strongholds[index].First;else run.RedScore+=rules.Strongholds[index].First;
            if(character>0)AddPersonal(run,character,rules.Strongholds[index].First,0,0);
        }
    }
    private static void AddPersonal(LocalArkRun run,long character,double building,double flag,int occupied)
    {
        if(character<=0)return; // bot marches (local-ark-battlefield-v4)
        var p=run.Personal.GetValueOrDefault(character);
        run.Personal[character]=(p.Building+building,p.Flag+flag,p.Occupied+occupied);
    }
    // Own rule (local-ark-battlefield-v3): the bot side takes the building that holds the Ark botArkRetakeMinutes after the Ark came
    // into a building of the blue side (delivery or capture). The blue garrison there goes home; the Ark stays in the building and
    // scores for the bot until blue takes the building back (occupation as for any foreign building).
    private long? BotRetakeDue(LocalArkRun run)=>S.BotArkRetakeMinutes>0 && run.Match.Red<0 && run.ArkState==3 && run.ArkBuilding>=0 &&
        run.Owner[run.ArkBuilding]==run.Match.Blue &&
        !run.Marches.Values.Any(m=>m.Bot && m.TargetIndex==run.ArkBuilding && m.State is "moving" or "fighting" or "occupying")?run.ArkSinceMs+S.BotArkRetakeMinutes*60_000L:null;
    private void BotTakesArk(LocalInstance instance,LocalArkRun run,long t,List<(long? To,byte[] Bytes)> output)
    {
        var index=run.ArkBuilding;
        Take(run,index,false);run.ArkHolder=0;run.ArkSinceMs=t;
        Log?.Invoke($"Ark battlefield: the bot takes {rules.Strongholds[index].Id} and the Ark with it");
        foreach(var m in run.Marches.Values.Where(o=>o.TargetIndex==index && o.Blue && o.State is "garrison" or "occupying").ToList())
        {
            GoHome(run,m,t);
            output.Add((null,SquareUpdate(instance,run,m,t)));
            output.Add((m.Character,Index(run,[m],t)));
        }
        output.Add((null,FortressUpdate(instance,run,index).Concat(Flag(run,instance,t)).Concat(Score(run)).ToArray()));
    }
    private void ArkAppear(LocalInstance instance,LocalArkRun run,List<(long? To,byte[] Bytes)> output)
    {
        run.ArkState=1;
        Log?.Invoke("Ark battlefield: the Ark appears on the altar");
        output.Add((null,Frame("ApiRuneUpdateNtf",new(){["Rune"]=Rune(run,instance)}).Concat(Flag(run,instance,run.ScoreMs)).ToArray()));
    }
    private void Arrive(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long t,List<(long? To,byte[] Bytes)> output)
    {
        var tick=LocalInstanceTransport.Tick(instance);
        if(m.State=="returning")
        {
            run.Marches.Remove(m.Id);
            output.Add((null,Disappear(m.Id,tick)));
            if(!m.Bot)output.Add((m.Character,Frame("ApiPlayerTroopIndexNtf",new(){["List"]=new object[]{new Dictionary<string,object?>{["TroopId"]=m.Id,["Action"]=2}}})
                .Concat(Barracks(run,m.Character)).ToArray()));
            return;
        }
        // local-ark-battlefield-v4: foreign troops in the target building -> fight first (the Ark carrier fights too).
        if(StartFight(instance,run,m,t,output))return;
        if(m.TargetArk && run.ArkState==1)
        {
            m.State="carrying";run.ArkState=2;run.ArkCarrier=m.Id;
            Log?.Invoke($"Ark battlefield: the Ark is picked up ({(m.Blue?"blue":"red")})");
            output.Add((null,Disappear(run.ArkId,tick).Concat(SquareUpdate(instance,run,m,t)).Concat(Flag(run,instance,t)).ToArray()));
        }
        else if(m.TargetIndex>=0 && run.Owner[m.TargetIndex]==m.Alliance)
        {
            m.State="garrison";
            Log?.Invoke($"Ark battlefield: march {m.Id} garrisons {rules.Strongholds[m.TargetIndex].Id}");
            output.Add((null,Disappear(m.Id,tick).Concat(FortressUpdate(instance,run,m.TargetIndex)).ToArray()));
            if(run.ArkState==2 && run.ArkCarrier==m.Id)Deliver(instance,run,m,m.TargetIndex,output);
        }
        else if(m.TargetIndex>=0 && rules.Strongholds[m.TargetIndex].Occupiable)
        {
            m.State="occupying";m.OccupyEndMs=t+rules.Strongholds[m.TargetIndex].OccupySeconds*1000L;
            output.Add((null,SquareUpdate(instance,run,m,t)));
        }
        else{m.State="stationed";output.Add((null,SquareUpdate(instance,run,m,t)));}
        if(!m.Bot)output.Add((m.Character,Index(run,[m],t)));
    }
    private void Occupied(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long t,List<(long? To,byte[] Bytes)> output)
    {
        var index=m.TargetIndex;var tick=LocalInstanceTransport.Tick(instance);
        Take(run,index,m.Blue,m.Character);m.State="garrison";
        Log?.Invoke($"Ark battlefield: {(m.Blue?"blue":"red")} occupies {rules.Strongholds[index].Id}");
        output.Add((null,Disappear(m.Id,tick).Concat(FortressUpdate(instance,run,index)).ToArray()));
        if(run.ArkState==2 && run.ArkCarrier==m.Id)Deliver(instance,run,m,index,output);
        else if(run.ArkState==3 && run.ArkBuilding==index)
        {
            // The stored Ark changes side with the building (whoever takes the building takes the Ark).
            run.ArkHolder=m.Character;run.ArkSinceMs=t;
            Log?.Invoke($"Ark battlefield: the Ark changes side with {rules.Strongholds[index].Id} ({(m.Blue?"blue":"red")})");
            output.Add((null,Flag(run,instance,t).Concat(Score(run)).ToArray()));
        }
        if(!m.Bot)output.Add((m.Character,Index(run,[m],t)));
        foreach(var other in run.Marches.Values.Where(o=>o.TargetIndex==index && o.Alliance!=m.Alliance && o.State is "garrison" or "occupying").ToList())
        {
            GoHome(run,other,t);
            output.Add((null,SquareUpdate(instance,run,other,t)));
            if(!other.Bot)output.Add((other.Character,Index(run,[other],t)));
        }
    }
    // Own rule (local-ark-battlefield-v2): a valid target for the carried Ark is any occupiable building of the carrier's side
    // (the client only shows "escort the Ark to a valid target" and leaves the rule to the server). Delivery: arkDeliveryPoints
    // once, then arkPointsPerMinute for the building's owner as long as the Ark stays there; whoever takes the building takes it.
    private void Deliver(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,int index,List<(long? To,byte[] Bytes)> output)
    {
        run.ArkState=3;run.ArkBuilding=index;run.ArkCarrier=0;run.ArkHolder=m.Character;run.ArkSinceMs=run.ScoreMs;
        if(m.Blue){run.BlueScore+=S.ArkDeliveryPoints;run.BlueArkScore+=S.ArkDeliveryPoints;}else{run.RedScore+=S.ArkDeliveryPoints;run.RedArkScore+=S.ArkDeliveryPoints;}
        AddPersonal(run,m.Character,0,S.ArkDeliveryPoints,0);
        Log?.Invoke($"Ark battlefield: the Ark is delivered to {rules.Strongholds[index].Id} ({(m.Blue?"blue":"red")}, +{S.ArkDeliveryPoints})");
        output.Add((null,Flag(run,instance,run.ScoreMs).Concat(FortressUpdate(instance,run,index)).Concat(Score(run)).ToArray()));
    }
    private void StartLeg(LocalArkFieldMarch m,(double X,double Y) from,(double X,double Y) to,long now,string state)
    {
        (m.FromX,m.FromY,m.ToX,m.ToY)=(from.X,from.Y,to.X,to.Y);
        var dist=Math.Sqrt((to.X-from.X)*(to.X-from.X)+(to.Y-from.Y)*(to.Y-from.Y));
        m.StartMs=now;m.EndMs=now+(long)Math.Ceiling(dist/S.MarchSpeed*1000);m.State=state;m.Leg++;
    }
    private void GoHome(LocalArkRun run,LocalArkFieldMarch m,long now)
    {
        var from=m.PositionAt(now);
        m.TargetIndex=-1;m.TargetArk=false;m.TargetId=0;
        StartLeg(m,from,(m.HomeX,m.HomeY),now,"returning");
    }
    // Recall (1014/1019): a carrier drops the Ark (back to the altar), a garrison leaves its building (the building stays with its side).
    private byte[] Recall(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long now,List<(long? To,byte[] Bytes)> broadcast)
    {
        var drop=new List<(long? To,byte[] Bytes)>();
        DropArk(instance,run,m,now,drop);
        var wasGarrison=m.State=="garrison" && m.TargetIndex>=0;var building=m.TargetIndex;
        GoHome(run,m,now);
        Log?.Invoke($"Ark battlefield recall {m.Id}: walks home, arrival in {(m.EndMs-now)/1000}s");
        broadcast.AddRange(drop);
        broadcast.Add((null,SquareUpdate(instance,run,m,now)));
        if(wasGarrison)broadcast.Add((null,FortressUpdate(instance,run,building)));
        return drop.SelectMany(d=>d.Bytes).Concat(SquareUpdate(instance,run,m,now)).Concat(Index(run,[m],now)).ToArray();
    }
    private void DropArk(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long now,List<(long? To,byte[] Bytes)> output)
    {
        if(run.ArkState!=2 || run.ArkCarrier!=m.Id)return;
        run.ArkState=1;run.ArkCarrier=0;
        Log?.Invoke($"Ark battlefield: carrier {m.Id} recalled before the delivery, the Ark returns to the altar");
        output.Add((null,Frame("ApiRuneUpdateNtf",new(){["Rune"]=Rune(run,instance)}).Concat(Flag(run,instance,now)).ToArray()));
    }

    // ---------------------------------------------------------------- requests
    private static long L(object? v)=>v switch{long l=>l,int i=>i,_=>0};
    private static (double X,double Y)? Point(object? v)=>v is IReadOnlyDictionary<string,object?> p && p.GetValueOrDefault("X") is float x && p.GetValueOrDefault("Y") is float y &&
        float.IsFinite(x) && float.IsFinite(y)?(x,y):null;
    private static double Dist((double X,double Y) a,(double X,double Y) b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    private (int Index,bool Ark,(double X,double Y) Pos)? Target(LocalArkRun run,long targetId,(double X,double Y)? dst)
    {
        for(var i=0;i<rules.Strongholds.Length;i++)if(run.StrongholdId(i)==targetId)return(i,false,(rules.Strongholds[i].X,rules.Strongholds[i].Y));
        if(targetId==run.ArkId && run.ArkState==1)return(-1,true,AltarPos);
        if(run.Marches.Values.FirstOrDefault(m=>m.Id==targetId) is { } march)return(-1,false,march.PositionAt(store.NowMs));
        if(dst is { } d)
        {
            // A destination inside a building's radius (or on the Ark at the altar) counts as that target (own rule; the client
            // may send only Dst or an id in another form).
            if(run.ArkState==1 && Dist(d,AltarPos)<=3)return(-1,true,AltarPos);
            for(var i=0;i<rules.Strongholds.Length;i++)
                if(rules.Strongholds[i].Occupiable && Dist(d,(rules.Strongholds[i].X,rules.Strongholds[i].Y))<=Math.Max(10,rules.Strongholds[i].Radius))
                    return(i,false,(rules.Strongholds[i].X,rules.Strongholds[i].Y));
            return(-1,false,(Math.Clamp(d.X,1,rules.MapSize-1),Math.Clamp(d.Y,1,rules.MapSize-1)));
        }
        return null;
    }
    private byte[]? Play(LocalInstance instance,LocalArkRun run,VersionedProtocolAdapter.GatewayFrame inner,long character,long now,Action<string>? log,
        List<(long? To,byte[] Bytes)> broadcast)
    {
        var f=inner.Fields??new Dictionary<string,object?>();
        var tick=LocalInstanceTransport.Tick(instance);
        switch(inner.ApiId)
        {
            case 3017: // Original DungeonHandler.GuestExitDungeonMapReq sends this inside 3005.
                // Same rule as plain 3014: leave the active map, keep the seat and marches for re-entry.
                run.OnMap.Remove(character);
                log?.Invoke($"Ark battlefield left: slot {run.Match.Slot} (wrapped 3017)");
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
            case 1012:
            {
                byte[] Fail(int code,(double X,double Y)? at=null)=>Frame("ApiDispatchTroopAck",new(){["Code"]=code,["Dst"]=LocalInstanceTransport.Pos(at?.X??0,at?.Y??0)});
                if(!run.Seats.TryGetValue(character,out var seat) || instance.Finished || now>=instance.EndMs)return Fail(LocalInstanceMaps.NotInThisDungeon);
                var target=Target(run,L(f.GetValueOrDefault("TargetId")),Point(f.GetValueOrDefault("Dst")));
                if(target is null)return Fail(LocalInstanceMaps.BadParam);
                var heroes=(f.GetValueOrDefault("Heros") as IEnumerable)?.OfType<IReadOnlyDictionary<string,object?>>().Select(h=>new Dictionary<string,object?>(h)).ToList()??[];
                var units=(f.GetValueOrDefault("Units") as IEnumerable)?.OfType<IReadOnlyDictionary<string,object?>>()
                    .Select(u=>(UnitId:(int)L(u.GetValueOrDefault("UnitId")),Count:L(u.GetValueOrDefault("Count")))).Where(u=>u.UnitId>0 && u.Count>0).ToList()??[];
                if(heroes.Count==0 || units.Count==0)return Fail(LocalInstanceMaps.BadParam,target.Value.Pos);
                if(run.HomeUnits.TryGetValue(character,out var pool))
                {
                    var used=Used(run,character);
                    if(units.Any(u=>u.Count>pool.Where(p=>p.UnitId==u.UnitId).Sum(p=>p.Count)-used.GetValueOrDefault(u.UnitId)))return Fail(LocalInstanceMaps.BadParam,target.Value.Pos);
                }
                if(run.Marches.Values.Count(m=>m.Character==character)>=MarchLimit)return Fail(LocalInstanceMaps.Forbid,target.Value.Pos);
                var home=CastlePos(run,character,seat);
                var march=new LocalArkFieldMarch
                {
                    Id=run.NextMarchId(),Character=character,Blue=seat.Blue,Alliance=AllianceOf(run,seat.Blue),Name=store.Alliances.Player(character)?.Name??"",
                    Heroes=heroes,Units=units,HomeX=home.X,HomeY=home.Y,TargetIndex=target.Value.Index,TargetArk=target.Value.Ark,
                    TargetId=L(f.GetValueOrDefault("TargetId")),Tag=f.GetValueOrDefault("Tag") as string??""
                };
                StartLeg(march,home,target.Value.Pos,now,"moving");
                run.Marches[march.Id]=march;
                var firstHero=heroes.Select(h=>(int)L(h.GetValueOrDefault("HeroId"))).FirstOrDefault(h=>h>0);
                if(firstHero>0)run.Hero.TryAdd(character,firstHero);
                log?.Invoke($"Ark battlefield march {march.Id}: to {(march.TargetArk?"the Ark":march.TargetIndex>=0?"building "+rules.Strongholds[march.TargetIndex].Id:"a point")}, arrival in {(march.EndMs-now)/1000}s (TargetId {f.GetValueOrDefault("TargetId")??"-"}, Dst {Point(f.GetValueOrDefault("Dst"))?.ToString()??"-"})");
                broadcast.Add((null,SquareUpdate(instance,run,march,now)));
                // The ack callback (WorldMgr p119/0) does not build the map object: the owner gets the square update too.
                return Frame("ApiDispatchTroopAck",new(){["Code"]=LocalInstanceMaps.CodeOk,["Square"]=Square(run,march,now),["Dst"]=LocalInstanceTransport.Pos(target.Value.Pos.X,target.Value.Pos.Y)})
                    .Concat(Index(run,[march],now)).Concat(SquareUpdate(instance,run,march,now)).Concat(Barracks(run,character)).ToArray();
            }
            case 1007:
            {
                var dst0=Point(f.GetValueOrDefault("Dst"));
                byte[] Fail(int code)=>Frame("ApiMoveAck",new(){["Dst"]=LocalInstanceTransport.Pos(dst0?.X??0,dst0?.Y??0),["Troops"]=Array.Empty<object>()});
                if(!run.Marches.TryGetValue(L(f.GetValueOrDefault("TroopId")),out var m) || m.Character!=character || m.State=="returning")return Fail(LocalInstanceMaps.BadParam);
                var target=Target(run,L(f.GetValueOrDefault("TargetId")),dst0);
                if(target is null)return Fail(LocalInstanceMaps.BadParam);
                var from=m.PositionAt(now);
                var carrying=run.ArkState==2 && run.ArkCarrier==m.Id;
                var left=m.State=="garrison"?m.TargetIndex:-1; // the building it leaves (its Troops change)
                m.TargetIndex=target.Value.Index;m.TargetArk=target.Value.Ark;m.TargetId=L(f.GetValueOrDefault("TargetId"));
                StartLeg(m,from,target.Value.Pos,now,"moving");
                log?.Invoke($"Ark battlefield move {m.Id}: to {(m.TargetArk?"the Ark":m.TargetIndex>=0?"building "+rules.Strongholds[m.TargetIndex].Id:"a point")}{(carrying?" carrying the Ark":"")}, arrival in {(m.EndMs-now)/1000}s (TargetId {f.GetValueOrDefault("TargetId")??"-"}, Dst {dst0?.ToString()??"-"})");
                var update=SquareUpdate(instance,run,m,now).Concat(carrying?Flag(run,instance,now):Array.Empty<byte>()).Concat(left>=0?FortressUpdate(instance,run,left):Array.Empty<byte>()).ToArray();
                broadcast.Add((null,update));
                return Frame("ApiMoveAck",new(){["Dst"]=LocalInstanceTransport.Pos(target.Value.Pos.X,target.Value.Pos.Y),["Troops"]=new object[]{new Dictionary<string,object?>
                    {["TroopId"]=m.Id,["SameTagert"]=false,["Src"]=LocalInstanceTransport.Pos(from.X,from.Y),["IsStraight"]=true}}}).Concat(Index(run,[m],now)).Concat(update).ToArray();
            }
            case 1009:
            {
                if(!run.Marches.TryGetValue(L(f.GetValueOrDefault("TroopId")),out var m) || m.Character!=character)return Comm(1009,LocalInstanceMaps.BadParam);
                if(m.Moving)
                {
                    var at=m.PositionAt(now);(m.ToX,m.ToY)=at;m.State="stationed";m.TargetIndex=-1;m.TargetArk=false;m.TargetId=0;
                    var stop=Frame("ApiMoveStopNtf",new(){["CharId"]=m.Id,["Pos"]=LocalInstanceTransport.Pos(at.X,at.Y),["Tick"]=tick});
                    broadcast.Add((null,stop));
                    return stop.Concat(Index(run,[m],now)).Concat(Comm(1009,LocalInstanceMaps.CodeOk)).ToArray();
                }
                return Comm(1009,LocalInstanceMaps.CodeOk);
            }
            case 1014:
            {
                if(!run.Marches.TryGetValue(L(f.GetValueOrDefault("TroopId")),out var m) || m.Character!=character)return Comm(1014,LocalInstanceMaps.BadParam);
                return Recall(instance,run,m,now,broadcast).Concat(Comm(1014,LocalInstanceMaps.CodeOk)).ToArray();
            }
            case 1019: // MultiReceiveTroopReq{TroopIds} (WorldMgr proto 125, "recall all")
            {
                var ids=(f.GetValueOrDefault("TroopIds") as IEnumerable)?.Cast<object?>().Select(L).ToList()??[];
                var own=ids.Select(id=>run.Marches.GetValueOrDefault(id)).OfType<LocalArkFieldMarch>().Where(m=>m.Character==character && m.State!="returning").ToList();
                if(own.Count==0)return Comm(1019,LocalInstanceMaps.BadParam);
                return own.SelectMany(m=>Recall(instance,run,m,now,broadcast)).Concat(Comm(1019,LocalInstanceMaps.CodeOk)).ToArray();
            }
            case 1010:
            {
                var (src,dst)=(Point(f.GetValueOrDefault("Src")),Point(f.GetValueOrDefault("Dst")));
                return Frame("ApiMovePathAck",new(){["Path"]=src is { } a && dst is { } b?new object[]{LocalInstanceTransport.Pos(a.X,a.Y),LocalInstanceTransport.Pos(b.X,b.Y)}:Array.Empty<object>()});
            }
            case 1050:
            {
                (double X,double Y)? At(object? id,object? pos)
                {
                    var cid=L(id);
                    if(cid>0)
                    {
                        if(run.Seats.FirstOrDefault(s=>run.CastleId(s.Value.Blue,s.Value.Seat)==cid) is {Key:>0} s)return CastlePos(run,s.Key,s.Value);
                        if(Target(run,cid,null) is { } t)return t.Pos;
                    }
                    return Point(pos);
                }
                var (src,dst)=(At(f.GetValueOrDefault("SrcCharId"),f.GetValueOrDefault("Src")),At(f.GetValueOrDefault("DstCharId"),f.GetValueOrDefault("Dst")));
                return Frame("ApiCharMovePathAck",new(){["Path"]=src is { } a && dst is { } b?new object[]{LocalInstanceTransport.Pos(a.X,a.Y),LocalInstanceTransport.Pos(b.X,b.Y)}:Array.Empty<object>()});
            }
            case 1137:
            {
                var id=L(f.GetValueOrDefault("CharId"));
                var used=run.Marches.TryGetValue(id,out var m)?m.Units.Sum(u=>u.Count):0L;
                return Frame("ApiGetCharTroopCapacityAck",new(){["Id"]=id,["Capacity"]=1_000_000L,["UsedCount"]=used});
            }
            case 1175:return Comm(1175,LocalInstanceMaps.CodeOk); // reachability: straight lines inside the map (own rule)
            case 1031: // RelocateCheckReq{Pos,ItemId} -> RelocateCheckAck{Code,ItemId}: ItemId 0 = the client then sends plain 3018
            {
                var code=TeleportCheck(run,character,Point(f.GetValueOrDefault("Pos")));
                log?.Invoke($"Ark battlefield teleport check: {Point(f.GetValueOrDefault("Pos"))?.ToString()??"-"} code {code}");
                return Frame("ApiRelocateCheckAck",new(){["Code"]=code,["ItemId"]=0,["SelfAura"]=Array.Empty<object>(),["OtherAura"]=Array.Empty<object>()});
            }
            case 1030: // wrapped RelocateReq{Type,Pos} (ItemId -1 path of ReqTeleport): same rule as plain 3018
            {
                var moved=new List<(long? To,byte[] Bytes)>();
                var code=Teleport(instance,run,character,Point(f.GetValueOrDefault("Pos")),now,moved,log);
                broadcast.AddRange(moved.Select(x=>(x.To,x.Bytes)));
                return moved.SelectMany(x=>x.Bytes).Concat(Comm(1030,code)).ToArray();
            }
            case 3113: // AsBattleMemberScoreReq (session-wrapped, AsBattleFieldHandler.GetPlayerRank): personal scores of every fighter of both sides
            {
                // Own rule (local-ark-battlefield-v1+member-score): the personal points already kept for the result page (building and Ark points
                // on the Flag column, enemy units killed on KillScore); gathering does not exist on this map. The client sorts and splits by side.
                return Frame("ApiAsBattleMemberScoreAck",new(){["List"]=run.Seats.Select(x=>(object)new Dictionary<string,object?>
                {
                    ["PlayerId"]=LocalInstanceMaps.PlayerId(x.Key),["Name"]=store.Alliances.Player(x.Key)?.Name??"",["AllianceId"]=AllianceOf(run,x.Value.Blue),
                    ["Avatar"]=LocalAvatar.Of(x.Key,"1"),["GatherScore"]=0,["KillScore"]=PersonalValue(run,x.Key,"KillScore"),
                    ["BuildingScore"]=PersonalValue(run,x.Key,"BuildingScore"),["FlagScore"]=PersonalValue(run,x.Key,"FlagScore")
                }).ToArray()});
            }
            case 1197:
            {
                var id=L(f.GetValueOrDefault("CharId"));
                var index=Enumerable.Range(0,rules.Strongholds.Length).FirstOrDefault(i=>run.StrongholdId(i)==id,-1);
                var garrison=index<0?[]:run.Marches.Values.Where(m=>m.TargetIndex==index && m.State=="garrison").ToList();
                var coming=index<0?[]:run.Marches.Values.Where(m=>m.TargetIndex==index && m.State is "moving" or "occupying").ToList();
                return Frame("ApiStrongholdDetailAck",new()
                {
                    ["Troops"]=garrison.Select(m=>(object)Troop(m)).ToArray(),["Marchs"]=coming.Select(m=>(object)Square(run,m,now)).ToArray(),
                    ["Captain"]=garrison.FirstOrDefault() is { } g?Captain(g):new Dictionary<string,object?>{["PlayerId"]=0L,["PlayerName"]="",["TroopId"]=0L,
                        ["Heros"]=Array.Empty<object>(),["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
                    ["TroopLimit"]=1_000_000L,["MarchLimit"]=100,["CharId"]=id,["RemUnitTypeList"]=Array.Empty<object>()
                });
            }
        }
        return null;
    }

    // ---------------------------------------------------------------- payloads
    // The troop window in the battlefield (UIObjectSendTroopsMain, session = the running battlefield) lists
    // DungeonHandler.GetTrainingUnitList(session), filled by a 1234 ApiCastleDetailTroopNtf processed in that session
    // (DungeonData.HandleApiCastleDetailTroopNtf -> TrainingUnitList = Units). Client test arkbf2-003: without it the window
    // said "no troops" (0/61 000). Own rule: the pool is the fighter's idle home units at entry minus the units of its
    // battlefield marches (nothing is booked at home).
    private byte[] Barracks(LocalArkRun run,long character,string channel="wrapped",bool full=false)
    {
        if(!run.HomeUnits.TryGetValue(character,out var home)){Log?.Invoke($"Ark battlefield troop pool: none for character {character}");return [];}
        var used=full?new Dictionary<int,long>():Used(run,character);
        Log?.Invoke($"Ark battlefield troop pool sent (1234, {channel}): "+string.Join(",",home.Select(u=>$"{u.UnitId}x{Math.Max(0,u.Count-used.GetValueOrDefault(u.UnitId))}")));
        return Frame("ApiCastleDetailTroopNtf",new()
        {
            ["Units"]=home.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=Math.Max(0,u.Count-used.GetValueOrDefault(u.UnitId)),
                ["MaxCount"]=u.Count,["Hurt"]=0L,["BadHurt"]=0L}).ToArray(),
            ["LowUnits"]=Array.Empty<object>(),["MaxLowUnitCapacity"]=0L,["ExtraBadHurt"]=Array.Empty<object>()
        });
    }
    private static Dictionary<string,object?> TroopHero(Dictionary<string,object?> h)=>new()
    {
        ["HeroId"]=(int)L(h.GetValueOrDefault("HeroId")),["Label"]=(int)Math.Max(1,L(h.GetValueOrDefault("Label"))),["Level"]=(int)Math.Max(1,L(h.GetValueOrDefault("Level"))),
        ["Star"]=(int)Math.Max(1,L(h.GetValueOrDefault("Star"))),["Awaked"]=h.GetValueOrDefault("Awaked") is true
    };
    private Dictionary<string,object?> Troop(LocalArkFieldMarch m)
    {
        var heroes=m.Heroes.Select(TroopHero).ToList();
        return new()
        {
            ["TroopId"]=m.Id,["PlayerId"]=LocalInstanceMaps.PlayerId(m.Character),["PlayerName"]=m.Name,["Heros"]=heroes.Cast<object>().ToArray(),
            ["HeroLevel"]=heroes.FirstOrDefault(h=>Equals(h["Label"],1))?["Level"]??1,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
            ["Units"]=m.Units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count,["MaxCount"]=u.Count}).ToArray(),
            ["SUnits"]=m.Units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=(int)Math.Min(int.MaxValue,u.Count),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Count)}).ToArray(),
            ["Tag"]=m.Tag
        };
    }
    private static Dictionary<string,object?> Captain(LocalArkFieldMarch m)=>new()
    {
        ["PlayerId"]=LocalInstanceMaps.PlayerId(m.Character),["PlayerName"]=m.Name,["TroopId"]=m.Id,
        ["Heros"]=m.Heroes.Select(h=>{var t=TroopHero(h);return (object)new Dictionary<string,object?>{["HeroId"]=t["HeroId"],["Level"]=t["Level"],["Star"]=t["Star"],["Label"]=t["Label"],
            ["Awaked"]=t["Awaked"],["Skills"]=Array.Empty<object>()};}).ToArray(),
        ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()
    };
    private Dictionary<string,object?> Square(LocalArkRun run,LocalArkFieldMarch m,long now)
    {
        var at=m.Moving?(m.FromX,m.FromY):(m.ToX,m.ToY);
        var (dx,dy)=(m.ToX-m.FromX,m.ToY-m.FromY);var len=Math.Sqrt(dx*dx+dy*dy);
        var c=CharInfo(m.Id,1,at.Item1,at.Item2,1f,m.Alliance);
        c["Dir"]=len>0.001?LocalInstanceTransport.Pos(dx/len,dy/len):LocalInstanceTransport.Pos(1,0);
        var square=new Dictionary<string,object?>
        {
            ["Char"]=c,["PlayerId"]=m.Bot?run.CastleBase+9000:LocalInstanceMaps.PlayerId(m.Character),["Name"]=m.Name,["State"]=m.Moving?2:3,["IsFighting"]=m.State is "occupying" or "fighting",
            ["Captain"]=Captain(m),["Troops"]=new object[]{Troop(m)},["CaptainCastlePos"]=LocalInstanceTransport.Pos(m.HomeX,m.HomeY)
        };
        if(m.Moving)
        {
            var start=LocalInstanceTransport.Pos(m.FromX,m.FromY);var end=LocalInstanceTransport.Pos(m.ToX,m.ToY);
            square["Move"]=new Dictionary<string,object?>
            {
                ["MoveId"]=(m.Id%1_000_000)*1000+m.Leg%1000,["Pos"]=start,["Path"]=new object[]{start,end},["Speed"]=(float)S.MarchSpeed,
                ["PosTs"]=m.StartMs,["PathIdx"]=0,["StartTs"]=m.StartMs,
                ["Target"]=new Dictionary<string,object?>{["CharId"]=m.TargetId,["PlayerId"]=0L,["AllianceId"]=m.TargetIndex>=0?run.Owner[m.TargetIndex]:0L}
            };
        }
        return square;
    }
    private byte[] SquareUpdate(LocalInstance instance,LocalArkRun run,LocalArkFieldMarch m,long now)
        =>Frame("ApiSquareUpdateNtf",new(){["Square"]=Square(run,m,now),["Tick"]=LocalInstanceTransport.Tick(instance)});
    private byte[] FortressUpdate(LocalInstance instance,LocalArkRun run,int index)
        =>Frame("ApiFortressUpdateNtf",new(){["Fortress"]=Fortress(run,rules.Strongholds[index],index),["Tick"]=LocalInstanceTransport.Tick(instance)})
            .Concat(StrongholdOwnershipUpdate(run,index)).ToArray();
    // The original client keeps its strategic stronghold list separately from world-map fortresses.
    // HandleAsBattleStrongholdNtf updates that list and its UI event; a fortress update alone leaves the old owner there.
    private byte[] StrongholdOwnershipUpdate(LocalArkRun run,int index)
        =>Frame("ApiAsBattleStrongholdNtf",new(){["CharId"]=run.StrongholdId(index),["AllianceId"]=run.Owner[index]});
    private byte[] Disappear(long id,int tick)=>Frame("ApiCharDisappearNtf",new(){["CharId"]=id,["Tick"]=tick});
    private Dictionary<string,object?> TargetInfo(LocalArkRun run,LocalArkFieldMarch m)
    {
        if(m.State=="returning" || m.TargetIndex<0 && !m.TargetArk)
            return new(){["CharId"]=m.State=="returning"?run.CastleId(m.Blue,run.Seats.TryGetValue(m.Character,out var s)?s.Seat:0):m.Id,
                ["Pos"]=LocalInstanceTransport.Pos(m.ToX,m.ToY),["CharType"]=m.State=="returning"?3:1};
        if(m.TargetArk)return new(){["CharId"]=run.ArkId,["Pos"]=LocalInstanceTransport.Pos(m.ToX,m.ToY),["CharType"]=13,["RuneType"]=1};
        var b=rules.Strongholds[m.TargetIndex];
        return new(){["CharId"]=run.StrongholdId(m.TargetIndex),["Pos"]=LocalInstanceTransport.Pos(b.X,b.Y),["CharType"]=4,["StrongholdType"]=b.Id};
    }
    // TroopIndexInfo (1005) of own marches; a garrison's carrier is its building (CharType Fortress 4 + StrongholdType).
    private byte[] Index(LocalArkRun run,IEnumerable<LocalArkFieldMarch> marches,long now)
    {
        var list=marches.Select(m=>
        {
            var pos=m.PositionAt(now);
            var index=new Dictionary<string,object?>
            {
                ["TroopId"]=m.Id,["Action"]=1,["Troop"]=Troop(m),["State"]=m.State switch{"garrison"=>8,"moving" or "returning"=>2,"fighting"=>LocalCombatRules.TroopStateAttack,_=>4},
                ["Pos"]=LocalInstanceTransport.Pos(pos.X,pos.Y),["StartTime"]=m.StartMs,["EndTime"]=m.EndMs,["CharId"]=m.Id,["CharType"]=1,
                ["Load"]=0d,["Collected"]=0d,["CollectStartTime"]=0L,["CollectSpeed"]=0d
            };
            if(m.State=="garrison")
            {
                var b=rules.Strongholds[m.TargetIndex];
                index["Carrier"]=new Dictionary<string,object?>{["CharId"]=run.StrongholdId(m.TargetIndex),["Pos"]=LocalInstanceTransport.Pos(b.X,b.Y),["CharType"]=4,["StrongholdType"]=b.Id};
            }
            else index["Carrier"]=new Dictionary<string,object?>{["CharId"]=m.Id,["Pos"]=LocalInstanceTransport.Pos(pos.X,pos.Y),["CharType"]=1};
            return (object)index;
        }).ToArray();
        return list.Length==0?[]:Frame("ApiPlayerTroopIndexNtf",new(){["List"]=list});
    }
    private Dictionary<string,object?> Rune(LocalArkRun run,LocalInstance instance)
    {
        var (x,y)=AltarPos;
        return new()
        {
            ["Char"]=CharInfo(run.ArkId,13,x,y,3f,0),["RuneCategory"]=3,["RuneType"]=1,["Level"]=1,["Buffs"]=Array.Empty<object>(),["Loots"]=Array.Empty<object>(),
            ["DisappearTick"]=LocalInstanceTransport.Tick(instance)+86_400
        };
    }
    private byte[] Flag(LocalArkRun run,LocalInstance instance,long now)
    {
        if(run.ArkState==1)
        {
            var (x,y)=AltarPos;
            return Frame("ApiAsBattleFlagUpdateNtf",new(){["Disappeared"]=false,["Char"]=CharInfo(run.ArkId,13,x,y,3f,0)});
        }
        if(run.ArkState==3 && run.ArkBuilding>=0)
        {
            var b=rules.Strongholds[run.ArkBuilding];
            return Frame("ApiAsBattleFlagUpdateNtf",new(){["Disappeared"]=false,["Char"]=CharInfo(run.StrongholdId(run.ArkBuilding),4,b.X,b.Y,b.Radius,run.Owner[run.ArkBuilding])});
        }
        if(run.ArkState==2 && run.Marches.TryGetValue(run.ArkCarrier,out var m))
        {
            var pos=m.PositionAt(now);
            var simple=new Dictionary<string,object?>{["CharId"]=m.Id,["Pos"]=LocalInstanceTransport.Pos(pos.X,pos.Y),["AllianceId"]=m.Alliance};
            if(Square(run,m,now).GetValueOrDefault("Move") is { } move)simple["Move"]=move;
            return Frame("ApiAsBattleFlagUpdateNtf",new(){["Disappeared"]=false,["Char"]=CharInfo(m.Id,1,pos.X,pos.Y,1f,m.Alliance),["SimpleSquare"]=simple});
        }
        return [];
    }
    private bool? FlagSide(LocalArkRun run)=>run.ArkState switch
    {
        2 when run.Marches.TryGetValue(run.ArkCarrier,out var c)=>c.Blue,
        3 when run.ArkBuilding>=0 && run.Owner[run.ArkBuilding]!=0=>run.Owner[run.ArkBuilding]==run.Match.Blue,
        _=>null
    };
    private byte[] Score(LocalArkRun run)=>Frame("ApiAsBattleWorldScoreNtf",new()
    {
        ["V1AllianceId"]=run.Match.Blue,["V1Score"]=(int)Math.Round(run.BlueScore),["V2AllianceId"]=run.Match.Red,["V2Score"]=(int)Math.Round(run.RedScore),
        // Remaining teleports per side (AsBattleFieldHandler.GetAllianceRelocateCount; GVGHUD shows cnt/Transmission_limit).
        ["V1RelocateCnt"]=Math.Max(0,S.TeleportLimit-run.BlueTeleports),["V2RelocateCnt"]=Math.Max(0,S.TeleportLimit-run.RedTeleports),
        ["V1FlagCnt"]=FlagSide(run)==true?1:0,["V2FlagCnt"]=FlagSide(run)==false?1:0
    });
    // ---------------------------------------------------------------- battle end (local-ark-battlefield-v3)
    // Client contract 1.1.12.20: NetCallbacks 3119 AsBattleReportNtf -> AsBattleFieldHandler.HandleAsBattleReportNtf (proto 129):
    // AsInfos -> blueAs/redAs (BuildAsBaseInfo), AsResult.V1/V2 -> blueAsResult/redAsResult by alliance id (totalScore =
    // FlagScore + BuildingScore + GatherScore), mvpData.result = the member of V1/V2.Members with PlayerId == MVPPlayerId,
    // BattleRstData, EVENT_AS_BATTLE_RESULT_NTF -> UIObjectGVGHUD (proto 21/15): GVGFinishBG + GVGVictory or GVGDefeat (by
    // isSelfWin). GVGVictory/GVGDefeat close after 5 s; OnDestroy opens GVGMVPPopUp only when mvpData.result is set (else the
    // client stays on the map), its OnDestroy GVGDataPopUp, whose OnDestroy opens GVGPersonalMedalPopUp when BattleRstMyData is
    // set (3118 AsBattleRecordNtf.FightRank -> BuildAsBattlePersonDatas; the popup reads entries 1..4: type in FlagScore,
    // KillScore, GatherScore, BuildingScore, HealingCnt, FightRate, Killed, BeKilled, score, avgScore, rank (medal 1..3)),
    // whose OnDestroy calls AsBattleFieldMgr.ExitBattleField(nil,"VIEW_NONE") = leave without a server request (LoadNormalMap).
    // Own rules: personal points = first-occupation and per-minute points of buildings the fighter's march took/holds first,
    // Ark delivery and Ark per-minute points to the fighter who delivered or took it; rank = place on the own side.
    private static readonly string[] RankTypes=["BuildingScore","FlagScore","GatherScore","KillScore"];
    private (int Total,int Flag) SideScore(LocalArkRun run,bool blue)
    {
        var total=(int)Math.Round(blue?run.BlueScore:run.RedScore);
        return(total,Math.Min(total,(int)Math.Round(blue?run.BlueArkScore:run.RedArkScore)));
    }
    private int PersonalValue(LocalArkRun run,long character,string type)
    {
        var p=run.Personal.GetValueOrDefault(character);
        // local-ark-battlefield-v4: KillScore = enemy units killed in fights (own rule: one point per unit).
        return type switch{"BuildingScore"=>(int)Math.Round(p.Building),"FlagScore"=>(int)Math.Round(p.Flag),
            "KillScore"=>(int)Math.Min(int.MaxValue,run.Fight.GetValueOrDefault(character).Kills),_=>0};
    }
    private Dictionary<string,object?> MemberResult(LocalArkRun run,long character)
    {
        var p=run.Personal.GetValueOrDefault(character);
        var (building,flag)=(PersonalValue(run,character,"BuildingScore"),PersonalValue(run,character,"FlagScore"));
        return new()
        {
            ["FlagScore"]=flag,["KillScore"]=PersonalValue(run,character,"KillScore"),["GatherScore"]=0,["BuildingScore"]=building,
            ["HealingCnt"]=run.Fight.GetValueOrDefault(character).Wounded,["OccupyCnt"]=p.Occupied,
            ["FightWin"]=0,["FightLose"]=0,["PlayerId"]=LocalInstanceMaps.PlayerId(character),["TotalScore"]=building+flag,
            ["Killed"]=run.Fight.GetValueOrDefault(character).Kills,["BeKilled"]=run.Fight.GetValueOrDefault(character).Lost,
            ["FlagCnt"]=0,["Exited"]=false
        };
    }
    private Dictionary<string,object?> SideResult(LocalArkRun run,bool blue,bool wins)
    {
        var (total,flag)=SideScore(run,blue);var alliance=AllianceOf(run,blue);
        return new()
        {
            ["AllianceId"]=alliance,["FlagCnt"]=FlagSide(run)==blue?1:0,["RelocateCnt"]=0,["OccupyRelocateTowerCnt"]=0,["FlagScore"]=flag,
            ["BuildingScore"]=total-flag,["GatherScore"]=0,["TotalScore"]=total,["IsWin"]=wins,
            ["Killed"]=run.Seats.Where(x=>x.Value.Blue==blue).Sum(x=>run.Fight.GetValueOrDefault(x.Key).Kills),["BeKilled"]=run.Seats.Where(x=>x.Value.Blue==blue).Sum(x=>run.Fight.GetValueOrDefault(x.Key).Lost),
            ["HealingCnt"]=run.Seats.Where(x=>x.Value.Blue==blue).Sum(x=>run.Fight.GetValueOrDefault(x.Key).Wounded),
            ["OccupyShCnt"]=run.Owner.Count(o=>o==alliance && o!=0),
            ["Members"]=run.Seats.Where(x=>x.Value.Blue==blue).Select(x=>x.Key).OrderBy(c=>c).Select(c=>(object)MemberResult(run,c)).ToArray()
        };
    }
    private Dictionary<string,object?> SideInfo(LocalArkRun run,bool blue,int score)
    {
        var alliance=AllianceOf(run,blue);var power=blue?run.Match.BluePower:run.Match.RedPower;
        if(alliance<=0)return new(){["IsBlue"]=blue,["AllianceId"]=alliance,["Abbr"]="OSR",["Name"]="Osiris Guardians",["Members"]=LocalArkStore.MaxPlayers,
            ["MemberMax"]=LocalArkStore.MaxPlayers,["ServerId"]=1,["Power"]=power,["Score"]=score,["Logo"]="1",["Leader"]="",["Idx"]=0,["MatchPower"]=power};
        var a=store.Alliances.Alliance(alliance);
        var idx=blue?run.Match.BlueIdx:run.Match.RedIdx;
        var team=store.Teams(alliance,run.Match.Cycle).FirstOrDefault(t=>t.Idx==idx);
        return new()
        {
            ["IsBlue"]=blue,["AllianceId"]=alliance,["Abbr"]=a?.Abbr??"",["Name"]=a?.Name??"",["Members"]=team?.Fighters??0,["MemberMax"]=LocalArkStore.MaxPlayers,
            ["ServerId"]=a?.Kingdom??1,["Power"]=power,["Score"]=score,["Logo"]=a?.Logo??"1",["Leader"]=a is null?"":store.Alliances.Player(a.Owner)?.Name??"",
            ["Idx"]=idx-1,["MatchPower"]=power
        };
    }
    private Dictionary<string,object?> Report(LocalArkRun run)
    {
        var (blue,_)=SideScore(run,true);var (red,_)=SideScore(run,false);var blueWins=blue>=red;
        var mvp=Mvp(run);
        return new()
        {
            ["AsInfos"]=new object[]{SideInfo(run,true,blue),SideInfo(run,false,red)},
            ["AsResult"]=new Dictionary<string,object?>
            {
                ["V1"]=SideResult(run,true,blueWins),["V2"]=SideResult(run,false,!blueWins),
                ["MVPPlayerId"]=mvp>0?LocalInstanceMaps.PlayerId(mvp):0L,["MVPHeroId"]=run.Hero.GetValueOrDefault(mvp),
                ["MVPName"]=mvp>0?store.Alliances.Player(mvp)?.Name??"":"",["MVPAvatar"]=mvp>0?LocalAvatar.Of(mvp,"1"):"1",["MVPHeroSkinId"]=0,
                ["HeroHistory"]=Array.Empty<object>()
            }
        };
    }
    // MVP: a fighter on the map with a commander (GVGMVPPopUp shows its portrait), highest personal total first.
    private long Mvp(LocalArkRun run)=>run.Seats.Keys.OrderByDescending(c=>run.Hero.ContainsKey(c))
        .ThenByDescending(c=>PersonalValue(run,c,"BuildingScore")+PersonalValue(run,c,"FlagScore")).ThenBy(c=>c).FirstOrDefault();
    private object[] FightRank(LocalArkRun run,long character)
    {
        var side=run.Seats.TryGetValue(character,out var seat)?seat.Blue:true;
        var mates=run.Seats.Where(x=>x.Value.Blue==side).Select(x=>x.Key).ToList();
        return RankTypes.Select(type=>
        {
            var score=PersonalValue(run,character,type);
            var rank=1+mates.Count(c=>c!=character && (PersonalValue(run,c,type)>score || PersonalValue(run,c,type)==score && c<character));
            return (object)new Dictionary<string,object?>{["Typ"]=type,["Score"]=score,["AvgScore"]=score,["Rank"]=rank,["BestCareer"]=false};
        }).ToArray();
    }
    // 3118 before 3119: BattleRstMyData must be set when GVGDataPopUp closes.
    private byte[] EndFrames(LocalArkRun run,long character)
        =>Frame("ApiAsBattleRecordNtf",new(){["FightRank"]=FightRank(run,character)}).Concat(Frame("ApiAsBattleReportNtf",Report(run))).ToArray();

    public const int StateFight=2; // AsBattleStateFight1
    private byte[] State(LocalInstance instance)=>Frame("ApiAsBattleStateNtf",new(){["State"]=StateFight,["StateEndTime"]=instance.EndMs});
    private byte[] MapInfo(LocalInstance instance,LocalArkRun run)=>Frame("ApiAsBattleMapInfoNtf",new()
    {
        ["OccupyLastTime"]=0L,["RelocateRadius"]=0L,["EndTime"]=instance.EndMs,["State"]=StateFight,["StateEndTime"]=instance.EndMs,
        ["MemberList"]=run.OnMap.Where(run.Seats.ContainsKey).Select(c=>
        {
            var seat=run.Seats[c];var (x,y)=CastlePos(run,c,seat);
            return (object)new Dictionary<string,object?>{["Pos"]=LocalInstanceTransport.Pos(x,y),["PlayerId"]=LocalInstanceMaps.PlayerId(c),["AllianceId"]=AllianceOf(run,seat.Blue)};
        }).ToArray(),
        ["MemWorks"]=Array.Empty<object>(),["MemberWork"]=Array.Empty<object>()
    });
}
