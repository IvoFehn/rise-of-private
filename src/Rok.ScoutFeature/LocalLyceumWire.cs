using System.Globalization;

// Protocol side of local-lyceum-v1/-v2 (docs/local-rules/lyceum.md), client 1.1.12.20 ExaminationV2Handler.ls,
// UIObjectImperialExam*_1078.ls, UIObjectAllUIEventMainPage_ExaminationSchedule.ls, NetCallbacks protos 325/603:
//  - Entry: the Library building (type 42) menu button and the client's own event centre entry "ExaminationSchedule"
//    (shown Monday..Sunday when WDays[6] is not None) both call EnterExamMainPanel: 950 then 968; the main panel opens
//    only in the 969 callback, ipairs(RS) without nil check -> RS always carries at least today's entry.
//  - ContestDetail replaces the whole client state (951/953/958): Closed=false, DayTS (ms, today 00:00 UTC), WDays 7
//    entries (Monday..Sunday) and MDays 42 entries (calendar from the Sunday on/before the 1st of the month) with the day type
//    (CDTDaily 1, CDTSaturday 2 = contest CTSupper, CDTSunday 4 = final CTFinal; GetExaminationTypeByDay reads WDays only);
//    the papers Daily/Supper/Final only once started (no paper = "Enter"). EnableFinal = CanEnterFinal (final rounds stay
//    "Unable" without it); EnableSupper is ignored by the client (CanEnterSupper is always true). TestStartTS/TestEndTS (ms),
//    when > 0, replace the round start/end of both weekend rounds (GetTodayExaminationInfo): used for the test override.
//  - Paper: Questions (Id, Solution/Answer 1..4 or 0 = not revealed/unanswered, -1 = timed out, Tag 0/1/2, Data "" = localized
//    examination_daily text), StartTS/EndTS ms (weekend: the round; the client matches the paper when StartTS < start+10 < EndTS
//    and times every question from StartTS), CurIdx = answered count (0-based next), Status 1 running / 2 finished,
//    VerifyPos 0 (no captcha), QuestionNoData false, Point.
//  - 954/956 -> typed ContestQuestionAck within 8 s (CurIdx required); daily: AccLoots only at the end and only when a score
//    threshold was reached (victory popup), otherwise the failure popup. Weekend: the ack is applied after the question's
//    time (RefreshFinalQuestion); after the last question, AccLoots present -> ImperialExamVictory2_1078 when RightNum *
//    PointPerQ >= 60 (CTSupper) / 80 (CTFinal), else ImperialExamFailPop2_1078 -> AccLoots always at the end.
//    961 -> CommAck OK. 959 -> ContestStatAck. 971 (after every revealed weekend answer) -> ContestOptionNumsAck.
//  - ContestRankV2Ntf 974 makes the client re-read 968 and open the ranking screen ImperialExamVictory2_1078 (or fills the
//    already open victory window: EVENT_EXAMINATION_RANKNTF).
public sealed class LocalLyceumWire(VersionedProtocolAdapter protocol,LocalLyceumStore store)
{
    public static readonly HashSet<string> Requests=new(StringComparer.Ordinal)
    {
        "ApiContestDetailReq","ApiContestStartReq","ApiContestAnswerReq","ApiContestHelpReq","ApiContestStatReq","ApiContestQuitReq","ApiContestHisResultReq",
        "ApiContestGetOptionNumsV2Req","ApiContestDelWrongAnswerV2Req"
    };
    public const int Daily=1; // ContestType CTNormal / ContestDayType CDTDaily
    public LocalLyceumStore Store=>store;
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiName is { } name && Requests.Contains(name);
    private byte[] Comm(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static long L(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is { } v and not string and not System.Collections.IEnumerable?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
    private static object[] Loots(IEnumerable<LocalLoot> loots)=>loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray();

    private Dictionary<string,object?> Question(LocalLyceumPaper p,int i,bool reveal)
    {
        var answered=p.Answers[i]!=0;
        return new()
        {
            ["Id"]=p.Questions[i].Id,["Solution"]=answered && reveal?p.Questions[i].Solution:0,["Answer"]=p.Answers[i],["Tag"]=p.Tags[i],
            ["Data"]=store.Rules.Data(p.Questions[i].Id),["WrongAnswer"]=Array.Empty<object>() // own text (questionSource local), "" = client table
        };
    }
    private Dictionary<string,object?> Paper(LocalLyceumPaper p)=>new()
    {
        ["Questions"]=Enumerable.Range(0,p.Questions.Length).Select(i=>(object)Question(p,i,true)).ToArray(),
        ["PaperType"]=p.Type,["StartTS"]=p.StartMs,["EndTS"]=store.PaperEndMs(p),["HelpCredit"]=p.HelpCredit,["RecoverCredit"]=0,
        ["CurIdx"]=p.CurIdx,["Status"]=p.Status,["QuestionNoData"]=false,["VerifyPos"]=0,["VerifyStatus"]=0,["Point"]=store.Points(p)
    };
    public Dictionary<string,object?> Detail(long character)
    {
        var day=store.Today;
        var type=store.TypeOf(day);
        // WDays Monday..Sunday of this week; MDays the 6x7 calendar from the Sunday on/before the 1st of the month (BuildMonthDays).
        var monday=LocalLyceumStore.Monday(day);
        var date=DateTimeOffset.FromUnixTimeMilliseconds(store.DayStartMs(day)).UtcDateTime;
        var first=day-(date.Day-1);
        var calendar=first-(int)new DateTime(date.Year,date.Month,1,0,0,0,DateTimeKind.Utc).DayOfWeek;
        var detail=new Dictionary<string,object?>
        {
            ["Closed"]=false,["DayTS"]=store.DayStartMs(day),["EnableSupper"]=type==LocalLyceumRules.Supper,
            ["EnableFinal"]=type==LocalLyceumRules.Final && store.FinalAllowed(character,day),["RecoverSupGet"]=0,
            ["MDays"]=Enumerable.Range(0,42).Select(k=>(object)LocalLyceumRules.DayType(store.TypeOf(calendar+k))).ToArray(),
            ["WDays"]=Enumerable.Range(0,7).Select(k=>(object)LocalLyceumRules.DayType(store.TypeOf(monday+k))).ToArray(),["TestStartTS"]=0L,["TestEndTS"]=0L
        };
        if(store.Paper(character,day) is { } paper)detail["Daily"]=Paper(paper);
        if(store.Paper(character,day,LocalLyceumRules.Supper) is { } supper)detail["Supper"]=Paper(supper);
        if(store.Paper(character,day,LocalLyceumRules.Final) is { } final)detail["Final"]=Paper(final);
        if(type!=LocalLyceumRules.Normal && store.TestRounds(day) && store.Round(character,day,type) is { } round)
        {
            detail["TestStartTS"]=round.Start;detail["TestEndTS"]=round.End;
        }
        return detail;
    }
    private object[] HistoryRows(long character)
    {
        var today=store.Today;
        var monday=LocalLyceumStore.Monday(today);
        var papers=store.Week(character,monday,today).GroupBy(p=>p.Day).ToDictionary(g=>g.Key,g=>g.ToArray());
        var rs=new List<object>();
        for(var d=monday;d<=today;d++)
        {
            // One entry per day (the client maps RS by day of month): the paper of the day's type, else any paper of that day.
            var dayType=store.TypeOf(d);
            var p=papers.TryGetValue(d,out var list)?list.FirstOrDefault(x=>x.Type==dayType)??list[0]:null;
            if(p is null && d!=today)continue;
            rs.Add(new Dictionary<string,object?>
            {
                ["DayTS"]=store.DayStartMs(d),["Type"]=p?.Type??dayType,["Status"]=p?.Status??0,["Eps"]=(int)Math.Min(int.MaxValue,p?.ElapsedSeconds??0),
                ["QNum"]=p?.Questions.Length??0,["QRight"]=p?.Right??0,["Gem"]=(int)Math.Min(int.MaxValue,store.RankGem(character,d)),["Point"]=p is null?0:store.Points(p)
            });
        }
        return rs.ToArray();
    }
    // Contest/final (client test inst200-005, 9/10 then "results are being calculated, please wait" forever): the 969 build
    // (ExaminationV2Handler proto 46) sets WaitRankData for a passed weekend paper without Gem, and ImperialExamVictory2_1078 fills
    // its ranking only from EVENT_EXAMINATION_RANKNTF, which HandleContestRankNtf (proto 54) dispatches in the callback of the 968
    // it sends itself (ReqHistoryInfos, without effect while another 968 is pending). Own rule: after a 968 ack for a finished
    // weekend paper whose ranking is not confirmed, the 974 is pushed alone rankPushDelayMs later; a 968 arriving within
    // rankConfirmSeconds after that push is the client's ReqHistoryInfos and confirms it (RankShown). Otherwise the next 968
    // schedules another push (at most RankPushLimit).
    public const int RankPushDelayMs=1500,RankConfirmSeconds=15,RankPushLimit=6;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(long,long,int),(long LastPushMs,int Pushes)> RankPushes=new();
    private byte[] WeekendRank(long character,long day,int type)
    {
        if(!store.Settings.RankScreen || store.Paper(character,day,type) is not {Status:2,RankShown:false})return [];
        var key=(character,day,type);var now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var state=RankPushes.GetValueOrDefault(key);
        if(state.Pushes>0 && now>=state.LastPushMs && now-state.LastPushMs<=RankConfirmSeconds*1000L)
        {
            if(store.MarkRankShown(character,day,type))
                LocalLyceumStore.Log("Lyceum rank confirmed: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+" (968 "+(now-state.LastPushMs)+" ms after push "+state.Pushes+")");
            RankPushes.TryRemove(key,out _);
            return [];
        }
        if(state.Pushes>=RankPushLimit)return [];
        if(state.Pushes>0 && now<state.LastPushMs)return []; // a push is still scheduled
        // Not before the victory window is open (client test inst200-007: pushed at paper end, HandleContestRankNtf's callback
        // opened ImperialExamVictory2_1078 with the list, then the paper-end flow (proto 20/1) opened it again without list ->
        // waiting tip after 10 s). The window opens when the last answer is shown: round start + the client's question timeline.
        var paper=store.Paper(character,day,type)!;
        var shown=paper.StartMs+(store.Rules.Contest(type)?.TimelineSeconds??0)*1000L;
        var delay=(int)Math.Clamp(shown+2000-store.NowMs,RankPushDelayMs,600_000);
        RankPushes[key]=(now+delay,state.Pushes+1);
        var rank=RankNtf(day,type);var pushes=state.Pushes+1;
        LocalLyceumStore.Log("Lyceum rank push scheduled: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+", push "+pushes+" in "+delay+" ms");
        _=Task.Run(async()=>
        {
            await Task.Delay(delay);
            var sent=await LocalInstanceTimers.Send(character,rank);
            LocalLyceumStore.Log("Lyceum rank push sent: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+", push "+pushes+", deliveries "+sent);
        });
        return [];
    }
    public byte[] RankNtf(long day,int type=LocalLyceumRules.Normal)=>protocol.Frame("ApiContestRankV2Ntf",new Dictionary<string,object?>
    {
        ["RankList"]=store.Ranking(day,store.Settings.RankSize,type).Select(r=>(object)new Dictionary<string,object?>
            {["Point"]=r.Points,["Name"]=r.Name,["Avatar"]=r.Avatar,["Abbr"]=r.Abbr,["Gem"]=r.Gem}).ToArray()
    });
    private byte[] QuestionAck(string ack,LocalLyceumAnswer a,bool reveal)
    {
        var p=a.Paper!;
        var fields=new Dictionary<string,object?>
        {
            ["Type"]=p.Type,["Question"]=Question(p,a.Index,reveal),["HelpCredit"]=p.HelpCredit,["RecoverCredit"]=0,["CurIdx"]=p.CurIdx,
            ["PaperStatus"]=p.Status,["RightNum"]=p.Right
        };
        if(a.NewLoots is {Length:>0} fresh)fields["Loots"]=new Dictionary<string,object?>{["Loots"]=Loots(fresh)};
        if(a.AccLoots is { } acc)fields["AccLoots"]=new Dictionary<string,object?>{["Loots"]=Loots(acc)};
        return protocol.Frame(ack,fields);
    }

    public LocalEventReply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        var api=frame.ApiId;
        store.Settle();
        switch(frame.ApiName)
        {
            case "ApiContestDetailReq":
            {
                var detail=Detail(character);
                var type=store.TypeOf(store.Today);
                if(type!=LocalLyceumRules.Normal)
                    LocalLyceumStore.Log("Lyceum detail: day "+store.Today+", today "+LocalLyceumRules.Name(type)+(store.Overridden(store.Today)?" (override "+store.Settings.TodayOverride+")":"")+
                        ", EnableFinal "+detail["EnableFinal"]+", TestStartTS "+detail["TestStartTS"]+", character "+character);
                return new(protocol.Frame("ApiContestDetailAck",detail),0,[]);
            }
            case "ApiContestHisResultReq":
            {
                var bytes=protocol.Frame("ApiContestHisResultAck",new Dictionary<string,object?>{["RS"]=HistoryRows(character)});
                // Ranking once after the own paper of today's type ended, AFTER the 968 ack: HandleContestRankNtf calls ReqHistoryInfos,
                // which returns silently while a 968 is still pending; with the ack done it sends a new 968 and opens the ranking screen
                // in its callback. Client test inst100-002: appended to the 950 reply (whose callback sends 968 at once) the window never
                // opened, and RankShown was already set.
                var day=store.Today;var type=store.TypeOf(day);
                if(type!=LocalLyceumRules.Normal)return new(bytes.Concat(WeekendRank(character,day,type)).ToArray(),0,[]);
                if(store.Settings.RankScreen && store.Paper(character,day,type) is {Status:2,RankShown:false} && store.MarkRankShown(character,day,type))
                {
                    var rank=RankNtf(day,type);
                    bytes=bytes.Concat(rank).ToArray();
                    LocalLyceumStore.Log("Lyceum rank window queued: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+
                        ", entries "+Math.Min(store.Settings.RankSize,store.Ranking(day,store.Settings.RankSize,type).Length)+" (974 after the 968 ack)");
                }
                return new(bytes,0,[]);
            }
            case "ApiContestStartReq":
            {
                var (code,_)=store.Start(account,character,(int)L(f,"Type"));
                return code==LocalLyceumStore.Ok?new(protocol.Frame("ApiContestStartAck",Detail(character)),0,[]):new(Comm(api,code),0,[]);
            }
            case "ApiContestAnswerReq":
            {
                var a=store.Answer(account,character,(int)L(f,"Type"),(int)L(f,"QID"),(int)L(f,"Answer"));
                if(a.Code!=LocalLyceumStore.Ok)return new(Comm(api,a.Code),0,[]);
                var head=new MemoryStream();
                if(a.Reward is {Resources.Length:>0} r)
                    head.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=r.Resources.GroupBy(v=>v.Type).Select(g=>g.Last()).OrderBy(v=>v.Type)
                        .Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.After}).ToArray()}));
                return new(head.ToArray(),a.Reward?.ItemEventId??0,QuestionAck("ApiContestAnswerAck",a,true));
            }
            case "ApiContestHelpReq":
            {
                var a=store.Help(account,character,(int)L(f,"Type"),(int)L(f,"QID"));
                return a.Code!=LocalLyceumStore.Ok?new(Comm(api,a.Code),0,[]):new(QuestionAck("ApiContestHelpAck",a,false),0,[]);
            }
            case "ApiContestStatReq":
            {
                var type=(int)L(f,"Type");
                var (total,pass)=store.Stats(store.Today,type is >=1 and <=3?type:LocalLyceumRules.Normal);
                return new(protocol.Frame("ApiContestStatAck",new Dictionary<string,object?>{["Type"]=type,["Total"]=total,["Pass"]=pass,["ActiveFail"]=0,["Wait"]=false}),0,[]);
            }
            case "ApiContestGetOptionNumsV2Req":
            {
                var index=(int)L(f,"Index");
                var counts=store.OptionNums(store.Today,(int)L(f,"Type"),index);
                return new(protocol.Frame("ApiContestGetOptionNumsV2Ack",new Dictionary<string,object?>{["OptionNumList"]=Enumerable.Range(0,4)
                    .Select(i=>(object)new Dictionary<string,object?>{["Index"]=index,["OptionId"]=i+1,["Num"]=counts[i]}).ToArray()}),0,[]);
            }
            // Exclusion cards (RecoverCredit) are always 0 (own rule): nothing to exclude.
            case "ApiContestDelWrongAnswerV2Req":return new(Comm(api,LocalLyceumStore.NoHelpCredit),0,[]);
            case "ApiContestQuitReq":return new(Comm(api,LocalLyceumStore.Ok),0,[]); // the paper stays running and can be resumed
            default:throw new InvalidDataException("Unhandled lyceum API");
        }
    }
}
