using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-lyceum-v1/-v2 (docs/local-rules/lyceum.md): Lyceum of Wisdom quiz. Section "lyceum" of
// ROK_LOCAL_GAME_RULES; missing or "enabled": false keeps ApiContestDetailReq with the idle net (Closed=true).
// Client 1.1.12.20 uses ExaminationV2Handler (no DyConst Contest_V2): the daily paper of WDays/MDays type CDTDaily,
// answer window from examination_const QuestType 1 (StartTime1V2 .. PreWait seconds after 00:00 UTC; the client computes
// it itself), questions from examination_daily (IsDelete 0; correct option = the AnswerN key ending in "_A"), score
// thresholds and loot from examination_rewardv2 QuestType 1 (Points -> rewards_Rewards Loot). Own rules: questions per
// paper, help credits and points per question (examination_const / client PointPerQ), threshold rewards booked when
// reached (ledger source lyceum, key d<day>:p<points>), a daily ranking (points desc, answering time asc, earlier finish)
// shown once after the own paper ends (ContestRankV2Ntf 974) and gem rewards for the best ranks of the previous day
// (ledger source lyceum-rank, paid lazily at the first Lyceum access of the next day).
// local-lyceum-v2 adds the weekend papers of the client: CDTSaturday (2) = contest CTSupper (2), CDTSunday (4) = final
// CTFinal (3) (ExaminationV2Handler GetTodayPaperType). Rounds, question count and pass line from examination_const
// QuestType 2/3 (StartTime1V2/StartTime2V2, TimeLimit, PreWait, QuestionAmountV2, PassPoints), points per question from
// the client constant ExaminationV2Data.PointPerQ (Supper 10, Final 5), thresholds from examination_rewardv2 QuestType 2/3.
// Test override (todayOverride / ROK_LYCEUM_DAY_OVERRIDE): today becomes daily/contest/final; contest and final then use a
// test round sent as ContestDetail.TestStartTS/TestEndTS (the client's own test hook, GetTodayExaminationInfo).
public sealed record LocalLyceumSettings(string Revision,int Questions,int HelpCredit,int PointsPerQuestion,bool RankScreen,int RankSize,long[] RankGems,
    string QuestionSource="local",string[]? WeekDays=null,string TodayOverride="off",string FinalQualification="none",int TestLeadSeconds=60)
{
    public const string RevisionPrefix="local-lyceum-",V2="local-lyceum-v2",OverrideVariable="ROK_LYCEUM_DAY_OVERRIDE";
    public static readonly string[] AllDaily=["daily","daily","daily","daily","daily","daily","daily"];
    // Default of local-lyceum-v2 (client tables: examination_const QuestType 2 Saturday contest, 3 Sunday final).
    public static readonly string[] WeekendSchedule=["daily","daily","daily","daily","daily","contest","final"];
    // Monday..Sunday; without "weekDays" local-lyceum-v1 keeps every day daily (behaviour before v2).
    public string[] Week=>WeekDays??AllDaily;
    public static LocalLyceumSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalLyceumSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var settings=Parse(doc.RootElement);
        // The environment switch wins over the rules field (test environments without an own rules file).
        if(settings is not null && Environment.GetEnvironmentVariable(OverrideVariable) is { Length:>0 } env)
        {
            var value=env.Trim().ToLowerInvariant();
            if(value is not ("off" or "daily" or "contest" or "final"))throw new InvalidDataException(OverrideVariable+" must be off, daily, contest or final");
            settings=settings with{TodayOverride=value};
        }
        return settings;
    }
    public static LocalLyceumSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("lyceum",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(RevisionPrefix,StringComparison.Ordinal))throw new InvalidDataException("Lyceum revision must start with "+RevisionPrefix);
        static T Get<T>(JsonElement e,string name,T fallback,Func<JsonElement,T> read)=>e.TryGetProperty(name,out var v)?read(v):fallback;
        var week=Get<string[]?>(s,"weekDays",null,v=>v.EnumerateArray().Select(x=>(x.GetString()??"").ToLowerInvariant()).ToArray())??
            (revision=="local-lyceum-v1"?null:WeekendSchedule);
        var settings=new LocalLyceumSettings(revision,Get(s,"questions",0,v=>v.GetInt32()),Get(s,"helpCredit",-1,v=>v.GetInt32()),Get(s,"pointsPerQuestion",10,v=>v.GetInt32()),
            Get(s,"rankScreen",true,v=>v.GetBoolean()),Get(s,"rankSize",100,v=>v.GetInt32()),
            Get(s,"rankGems",new long[]{500,300,200,100,100},v=>v.EnumerateArray().Select(x=>x.GetInt64()).ToArray()),
            Get(s,"questionSource","local",v=>v.GetString()??""),week,
            Get(s,"todayOverride","off",v=>(v.GetString()??"off").ToLowerInvariant()),Get(s,"finalQualification","none",v=>v.GetString()??""),
            Get(s,"testLeadSeconds",60,v=>v.GetInt32()));
        if(settings.QuestionSource is not ("local" or "client"))throw new InvalidDataException("lyceum.questionSource must be local or client");
        if(settings.Week.Length!=7 || settings.Week.Any(d=>d is not ("daily" or "contest" or "final")))throw new InvalidDataException("lyceum.weekDays must list 7 of daily, contest, final");
        if(settings.TodayOverride is not ("off" or "daily" or "contest" or "final"))throw new InvalidDataException("lyceum.todayOverride must be off, daily, contest or final");
        if(settings.FinalQualification is not ("none" or "contest"))throw new InvalidDataException("lyceum.finalQualification must be none or contest");
        if(settings.Questions is <0 or >50 || settings.HelpCredit is < -1 or >20 || settings.PointsPerQuestion is <1 or >100 || settings.RankSize is <1 or >1000 ||
           settings.RankGems.Length>1000 || settings.RankGems.Any(g=>g<0) || settings.TestLeadSeconds is <10 or >3600)
            throw new InvalidDataException("Invalid local lyceum rules");
        return settings;
    }
}
public sealed record LocalLyceumQuestion(int Id,int Solution);
// Own question text (questionSource "local"): sent as ContestQuestion.Data JSON {"Q":..,"C":[4 options]} (ExaminationV2Handler
// proto 23 GetQuestionShowInfo shows Data literally; with Data "" it would look up examination_daily.Question/AnswerN via
// Utils.GetText, but this client has no QUIZ_* texts: lc_quiz.dat holds only the 196 LC_QUIZ_* UI keys -> empty rows,
// client test arena-001).
public sealed record LocalLyceumText(int Id,string Question,string[] Options,int Solution)
{
    private static readonly JsonSerializerOptions Raw=new(){Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping};
    public string Data=>JsonSerializer.Serialize(new Dictionary<string,object>{["Q"]=Question,["C"]=Options},Raw);
}
public sealed record LocalLyceumThreshold(int Points,int LootId,LocalLoot[] Loots);
// Weekend paper of examination_const QuestType 2 (CTSupper) or 3 (CTFinal). Limits = Limit1..Limit4 seconds per question
// (questions 1-5, 6-10, 11-15, 16-20; 0 -> client default 10), ShowTime = Waittime (ExaminationV2Handler SetQuestionTimes).
public sealed record LocalLyceumContest(int Type,int Questions,int PointsPerQuestion,int PassPoints,long Start1,long Start2,long TimeLimit,long PreWait,long ShowTime,
    int[] Limits,IReadOnlyList<LocalLyceumThreshold> Thresholds,int HelpCredit)
{
    public long Limit(int index1)=>index1<=5?Limits[0]:index1<=10?Limits[1]:index1<=15?(Limits[2]>0?Limits[2]:10):Limits[3]>0?Limits[3]:10;
    // Seconds from the round start until the last answer is shown (question i: StartTs .. StartTs+Limit-1, shown ShowTime+1 later).
    public long TimelineSeconds=>Enumerable.Range(1,Questions).Sum(i=>Limit(i)+ShowTime);
}
public sealed class LocalLyceumRules
{
    public const string Revision="local-lyceum-v1";
    public const int Normal=1,Supper=2,Final=3; // ContestType
    public const int CdtDaily=1,CdtSaturday=2,CdtSunday=4; // ContestDayType
    public static int DayType(int paperType)=>paperType switch{Supper=>CdtSaturday,Final=>CdtSunday,_=>CdtDaily};
    public static string Name(int paperType)=>paperType switch{Supper=>"CTSupper",Final=>"CTFinal",_=>"CTNormal"};
    public static int TypeOf(string kind)=>kind switch{"contest"=>Supper,"final"=>Final,_=>Normal};
    public LocalLyceumSettings Settings {get;}
    public IReadOnlyList<LocalLyceumQuestion> Pool {get;}
    public IReadOnlyDictionary<int,LocalLyceumText> Texts {get;}=new Dictionary<int,LocalLyceumText>();
    // ContestQuestion.Data: the own text as JSON, "" for client table questions (questionSource "client").
    public string Data(int id)=>Texts.TryGetValue(id,out var t)?t.Data:"";
    public IReadOnlyList<LocalLyceumThreshold> Thresholds {get;}
    public int Questions {get;}
    public int HelpCredit {get;}
    public long OpenSeconds {get;}
    public long CloseSeconds {get;}
    public LocalLyceumContest SupperPaper {get;}
    public LocalLyceumContest FinalPaper {get;}
    public LocalLyceumContest? Contest(int type)=>type switch{Supper=>SupperPaper,Final=>FinalPaper,_=>null};
    public IReadOnlyList<LocalLyceumThreshold> ThresholdsOf(int type)=>Contest(type)?.Thresholds??Thresholds;
    public int QuestionsOf(int type)=>Contest(type)?.Questions??Questions;
    public int PointsPerQuestion(int type)=>Contest(type)?.PointsPerQuestion??Settings.PointsPerQuestion;
    public LocalLyceumRules(LocalLyceumSettings settings,Func<string,Dictionary<string,JsonElement>[]> table)
    {
        Settings=settings;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        static long N(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(long)v.GetDouble():0;
        var pool=new List<LocalLyceumQuestion>();
        if(settings.QuestionSource=="local")
        {
            Texts=LocalLyceumCatalog.Build();
            pool.AddRange(Texts.Values.Select(t=>new LocalLyceumQuestion(t.Id,t.Solution)));
        }
        else foreach(var r in table("examination_daily"))
        {
            if(N(r,"IsDelete")!=0)continue;
            var options=new[]{S(r,"Answer1"),S(r,"Answer2"),S(r,"Answer3"),S(r,"Answer4")};
            var correct=Array.FindIndex(options,o=>o.EndsWith("_A",StringComparison.Ordinal));
            if(correct<0 || options.Count(o=>o.EndsWith("_A",StringComparison.Ordinal))!=1)continue;
            pool.Add(new((int)N(r,"Id"),correct+1));
        }
        Pool=pool.OrderBy(q=>q.Id).ToArray();
        var consts=table("examination_const");
        var daily=consts.FirstOrDefault(r=>N(r,"QuestType")==1)??throw new InvalidDataException("examination_const QuestType 1 missing");
        Questions=settings.Questions>0?settings.Questions:(int)N(daily,"QuestionAmountV2");
        HelpCredit=settings.HelpCredit>=0?settings.HelpCredit:(int)N(daily,"HelpCredit");
        OpenSeconds=N(daily,"StartTime1V2");CloseSeconds=N(daily,"PreWait");
        if(Questions<=0 || Pool.Count<Questions || CloseSeconds<=OpenSeconds || CloseSeconds>86400)throw new InvalidDataException("Lyceum question pool or daily window invalid");
        var rewards=table("rewards_Rewards").GroupBy(r=>(int)N(r,"ID")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>N(r,"DefaultSortIndex")).Select(r=>new LocalLoot((int)N(r,"Type"),(int)N(r,"SubType"),N(r,"Value"))).ToArray());
        var rewardRows=table("examination_rewardv2");
        LocalLyceumThreshold[] ThresholdRows(int type)=>rewardRows.Where(r=>N(r,"QuestType")==type && N(r,"Loot")>0)
            .Select(r=>new LocalLyceumThreshold((int)N(r,"Points"),(int)N(r,"Loot"),rewards.GetValueOrDefault((int)N(r,"Loot"))??[])).OrderBy(t=>t.Points).ToArray();
        Thresholds=ThresholdRows(Normal);
        // ExaminationV2Data.PointPerQ = {Normal 10, Supper 10, Final 5}: the client computes the score itself (GetTotalScore).
        LocalLyceumContest ContestRow(int type,int pointsPerQuestion)
        {
            var c=consts.FirstOrDefault(r=>N(r,"QuestType")==type)??throw new InvalidDataException("examination_const QuestType "+type+" missing");
            var contest=new LocalLyceumContest(type,(int)N(c,"QuestionAmountV2"),pointsPerQuestion,(int)N(c,"PassPoints"),N(c,"StartTime1V2"),N(c,"StartTime2V2"),
                N(c,"TimeLimit"),N(c,"PreWait"),N(c,"Waittime"),[(int)N(c,"Limit1"),(int)N(c,"Limit2"),(int)N(c,"Limit3"),(int)N(c,"Limit4")],ThresholdRows(type),(int)N(c,"HelpCredit"));
            if(contest.Questions<=0 || Pool.Count<contest.Questions || contest.TimeLimit<=0 || contest.TimelineSeconds>contest.TimeLimit || contest.PassPoints<=0)
                throw new InvalidDataException("Lyceum weekend paper "+type+" invalid");
            return contest;
        }
        SupperPaper=ContestRow(Supper,10);FinalPaper=ContestRow(Final,5);
    }
    public LocalLyceumQuestion[] Pick(long character,long day,int type=Normal)
    {
        // Daily seed unchanged (papers of local-lyceum-v1); weekend papers mix in their type.
        var seed=unchecked((ulong)character*0x9E3779B97F4A7C15UL+(ulong)day*0xBF58476D1CE4E5B9UL+0x4C59434555UL+(type==Normal?0UL:(ulong)type*0x94D049BB133111EBUL));
        var rng=new LocalArenaRules.ArenaRandom(seed);
        var pool=Pool.ToList();var picked=new List<LocalLyceumQuestion>();var count=QuestionsOf(type);
        while(picked.Count<count){var i=rng.Below(pool.Count);picked.Add(pool[i]);pool.RemoveAt(i);}
        return picked.ToArray();
    }
}

public sealed record LocalLyceumPaper(long Character,long Day,LocalLyceumQuestion[] Questions,int[] Answers,int[] Tags,int HelpCredit,int Right,int Status,long StartMs,long FinishMs,bool RankShown,
    int Type=LocalLyceumRules.Normal)
{
    // Answered (or skipped = -1 on weekend papers) questions.
    public int CurIdx=>Answers.Count(a=>a!=0);
    public long ElapsedSeconds=>FinishMs>0?Math.Max(0,(FinishMs-StartMs)/1000):0;
}
public sealed record LocalLyceumRankRow(long Character,string Name,string Avatar,string Abbr,int Points,long Elapsed,long Gem);
public sealed record LocalLyceumAnswer(int Code,LocalLyceumPaper? Paper=null,int Index=0,LocalLoot[]? NewLoots=null,LocalLoot[]? AccLoots=null,LocalRewardResult? Reward=null);

public sealed class LocalLyceumStore : IDisposable
{
    public const string Source="lyceum",RankSource="lyceum-rank";
    // Original ErrorCode values: OK 1, BadParam 4, ContestPaperAlreadyClosed 9100, ContestInvalidPaperType 9101,
    // ContestNotStartDayType 9104, ContestNotStartTimeGap 9105, ContestPaperNotActivated 9106, ContestQuestionIdMismatch 9107,
    // ContestNoHelpCredit 9108, ContestAlreadyStarted 9110.
    public const int Ok=1,BadParam=4,PaperClosed=9100,InvalidType=9101,NotStartDayType=9104,NotStartTimeGap=9105,NotActivated=9106,QuestionMismatch=9107,NoHelpCredit=9108,AlreadyStarted=9110;
    public static LocalLyceumStore? Current {get;private set;}
    // Server log lines (client test protocol): stdout of the host.
    public static Action<string> Log {get;set;}=line=>Console.WriteLine(line);
    public LocalLyceumRules Rules {get;}
    public LocalLyceumSettings Settings=>Rules.Settings;
    public LocalRewardGranter Rewards {get;}
    public LocalAllianceStore? Alliances {get;set;}
    private readonly NpgsqlDataSource _data;
    public static readonly LocalResetClock Clock=LocalResetClock.Utc;
    public long NowMs=>Rewards.NowMs;
    public LocalLyceumStore(string connection,LocalLyceumRules rules,LocalRewardGranter rewards)
    {
        Rules=rules;Rewards=rewards;_data=NpgsqlDataSource.Create(connection);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519400)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_lyceum_v1_papers(
              character_id bigint NOT NULL REFERENCES characters(id),day bigint NOT NULL,account_id bigint NOT NULL,
              questions jsonb NOT NULL,answers jsonb NOT NULL,tags jsonb NOT NULL,help_credit integer NOT NULL,right_count integer NOT NULL DEFAULT 0,
              status integer NOT NULL,start_ms bigint NOT NULL,finish_ms bigint NOT NULL DEFAULT 0,rank_shown boolean NOT NULL DEFAULT false,
              updated_ms bigint NOT NULL,paper_type integer NOT NULL DEFAULT 1,PRIMARY KEY(character_id,day,paper_type));
            CREATE INDEX IF NOT EXISTS local_lyceum_v1_papers_day ON local_lyceum_v1_papers(day,status);
            CREATE TABLE IF NOT EXISTS local_lyceum_v1_meta(key text PRIMARY KEY,value bigint NOT NULL);
            """);
        // local-lyceum-v2: papers of local-lyceum-v1 tables (key character, day) become daily papers (paper_type 1) of the key
        // (character, day, paper_type); a weekend paper may exist beside the daily paper of the same day (test override).
        Exec(db,tx,"""
            ALTER TABLE local_lyceum_v1_papers ADD COLUMN IF NOT EXISTS paper_type integer NOT NULL DEFAULT 1;
            DO $$BEGIN
              IF NOT EXISTS(SELECT 1 FROM pg_index i JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=ANY(i.indkey)
                            WHERE i.indrelid='local_lyceum_v1_papers'::regclass AND i.indisprimary AND a.attname='paper_type') THEN
                ALTER TABLE local_lyceum_v1_papers DROP CONSTRAINT local_lyceum_v1_papers_pkey;
                ALTER TABLE local_lyceum_v1_papers ADD PRIMARY KEY(character_id,day,paper_type);
              END IF;
            END$$;
            """);
        Exec(db,tx,"INSERT INTO local_lyceum_v1_meta VALUES('rank',$1) ON CONFLICT DO NOTHING",Clock.DayIndex(NowMs)-1);
        tx.Commit();
    }
    public static void Install(LocalLyceumStore? store)=>Current=store;
    public void Dispose()=>_data.Dispose();

    public long DayStartMs(long day)=>Clock.DayStartMs(day);
    public long Today=>Clock.DayIndex(NowMs);
    public long OpenMs(long day)=>DayStartMs(day)+Rules.OpenSeconds*1000;
    public long CloseMs(long day)=>DayStartMs(day)+Rules.CloseSeconds*1000;
    public static long Monday(long day)=>day-((day%7+7+3)%7); // day 0 = Thursday 1970-01-01

    // ---------------------------------------------------------------- schedule (local-lyceum-v2)
    // Paper type of a day: weekDays (Monday..Sunday); today the test override when set.
    public bool Overridden(long day)=>Settings.TodayOverride!="off" && day==Today;
    public int TypeOf(long day)=>LocalLyceumRules.TypeOf(Overridden(day)?Settings.TodayOverride:Settings.Week[(int)(day-Monday(day))]);
    // Test round (override contest/final only): the next full minute at least testLeadSeconds ahead, or the round of the own
    // paper. Sent as ContestDetail.TestStartTS/TestEndTS, which the client uses instead of StartTime1V2/2V2 + TimeLimit.
    public bool TestRounds(long day)=>Overridden(day) && Settings.TodayOverride is "contest" or "final";
    private long NextTestStart(long now)=>(now+Settings.TestLeadSeconds*1000L+59_999)/60_000*60_000;
    // Round (start, end ms) of a weekend paper today: the own paper's round, else the test round or the first table round
    // (StartTime1V2/StartTime2V2 after 00:00 UTC) that has not ended; null = no round left today.
    public (long Start,long End)? Round(long character,long day,int type)
    {
        var contest=Rules.Contest(type);
        if(contest is null)return null;
        if(Paper(character,day,type) is { } own)return(own.StartMs,own.StartMs+contest.TimeLimit*1000);
        var now=NowMs;
        if(TestRounds(day)){var start=NextTestStart(now);return(start,start+contest.TimeLimit*1000);}
        foreach(var offset in new[]{contest.Start1,contest.Start2}.Distinct().Order())
        {
            var start=DayStartMs(day)+offset*1000;
            if(now<start+contest.TimeLimit*1000)return(start,start+contest.TimeLimit*1000);
        }
        return null;
    }
    public long PaperEndMs(LocalLyceumPaper p)=>Rules.Contest(p.Type) is { } c?p.StartMs+c.TimeLimit*1000:CloseMs(p.Day);
    // Final qualification (own rule): "none" = everybody, "contest" = this week's contest with at least its PassPoints.
    public bool FinalAllowed(long character,long day)
    {
        if(Settings.FinalQualification=="none")return true;
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_lyceum_v1_papers WHERE character_id=$1 AND paper_type=$2 AND day BETWEEN $3 AND $4 AND right_count*$5>=$6)",
            character,LocalLyceumRules.Supper,Monday(day),day,Rules.SupperPaper.PointsPerQuestion,Rules.SupperPaper.PassPoints) is true;
    }

    private static readonly JsonSerializerOptions Json=new();
    private const string Columns="questions::text,answers::text,tags::text,help_credit,right_count,status,start_ms,finish_ms,rank_shown,paper_type";
    private static LocalLyceumPaper Row(NpgsqlDataReader r,long character,long day)=>new(character,day,JsonSerializer.Deserialize<LocalLyceumQuestion[]>(r.GetString(0),Json)!,
        JsonSerializer.Deserialize<int[]>(r.GetString(1))!,JsonSerializer.Deserialize<int[]>(r.GetString(2))!,r.GetInt32(3),r.GetInt32(4),r.GetInt32(5),r.GetInt64(6),r.GetInt64(7),
        r.GetBoolean(8),r.GetInt32(9));
    private LocalLyceumPaper? Read(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long day,int type,bool forUpdate=false)
    {
        using var c=Cmd(db,tx,"SELECT "+Columns+" FROM local_lyceum_v1_papers WHERE character_id=$1 AND day=$2 AND paper_type=$3"+(forUpdate?" FOR UPDATE":""),character,day,type);
        using var r=c.ExecuteReader();
        return r.Read()?Row(r,character,day):null;
    }
    private void Write(NpgsqlConnection db,NpgsqlTransaction tx,LocalLyceumPaper p,long now)=>
        Exec(db,tx,"UPDATE local_lyceum_v1_papers SET answers=$3::jsonb,tags=$4::jsonb,help_credit=$5,right_count=$6,status=$7,finish_ms=$8,rank_shown=$9,updated_ms=$10 WHERE character_id=$1 AND day=$2 AND paper_type=$11",
            p.Character,p.Day,JsonSerializer.Serialize(p.Answers),JsonSerializer.Serialize(p.Tags),p.HelpCredit,p.Right,p.Status,p.FinishMs,p.RankShown,now,p.Type);
    // A running paper ends with its window (daily: PreWait; weekend: round start + TimeLimit); it then counts as finished at the end.
    private LocalLyceumPaper Close(NpgsqlConnection db,NpgsqlTransaction tx,LocalLyceumPaper p,long now)
    {
        p=Refresh(db,tx,p,now);
        var end=PaperEndMs(p);
        if(p.Status!=1 || now<end)return p;
        var closed=p with{Status=2,FinishMs=end};Write(db,tx,closed,now);
        Log("Lyceum paper closed at window end: day "+p.Day+", type "+LocalLyceumRules.Name(p.Type)+", character "+p.Character+", answered "+p.CurIdx+"/"+p.Questions.Length+
            ", points "+Points(closed));
        return closed;
    }
    // A running paper whose open questions come from another question source (e.g. started with questionSource "client"
    // before the switch to "local", client test arena-002) gets those open questions replaced from the current pool
    // (deterministic per character and day, no repeats); answered questions, their answers and the score stay.
    private LocalLyceumPaper Refresh(NpgsqlConnection db,NpgsqlTransaction tx,LocalLyceumPaper p,long now)
    {
        if(p.Status!=1)return p;
        var known=Rules.Pool.Select(q=>q.Id).ToHashSet();
        var stale=Enumerable.Range(0,p.Questions.Length).Where(i=>p.Answers[i]==0 && !known.Contains(p.Questions[i].Id)).ToArray();
        if(stale.Length==0)return p;
        var used=p.Questions.Select(q=>q.Id).ToHashSet();
        var fresh=new Queue<LocalLyceumQuestion>(Rules.Pick(p.Character,p.Day,p.Type).Concat(Rules.Pool).Where(q=>!used.Contains(q.Id)).DistinctBy(q=>q.Id));
        if(fresh.Count<stale.Length)return p;
        var questions=(LocalLyceumQuestion[])p.Questions.Clone();var tags=(int[])p.Tags.Clone();
        foreach(var i in stale){questions[i]=fresh.Dequeue();tags[i]=0;}
        var refreshed=p with{Questions=questions,Tags=tags};
        Exec(db,tx,"UPDATE local_lyceum_v1_papers SET questions=$3::jsonb,tags=$4::jsonb,updated_ms=$5 WHERE character_id=$1 AND day=$2 AND paper_type=$6",
            p.Character,p.Day,JsonSerializer.Serialize(questions,Json),JsonSerializer.Serialize(tags),now,p.Type);
        return refreshed;
    }
    public LocalLyceumPaper? Paper(long character,long day,int type=LocalLyceumRules.Normal)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var p=Read(db,tx,character,day,type,true);
        if(p is not null)p=Close(db,tx,p,NowMs);
        tx.Commit();return p;
    }
    public int Points(LocalLyceumPaper p)=>p.Right*Rules.PointsPerQuestion(p.Type);
    public LocalLoot[] Reached(int points,int type=LocalLyceumRules.Normal)=>Rules.ThresholdsOf(type).Where(t=>t.Points<=points).SelectMany(t=>t.Loots).Where(Rewards.Admitted)
        .GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value))).ToArray();
    private static string Key(long day,int type,string rest)=>"d"+day.ToString(CultureInfo.InvariantCulture)+(type==LocalLyceumRules.Normal?"":":t"+type.ToString(CultureInfo.InvariantCulture))+":"+rest;
    private static string Utc(long ms)=>DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime.ToString("HH:mm:ss",CultureInfo.InvariantCulture);

    // ---------------------------------------------------------------- start (952)
    public (int Code,LocalLyceumPaper? Paper) Start(long account,long character,int type)
    {
        Settle();
        if(type is not (LocalLyceumRules.Normal or LocalLyceumRules.Supper or LocalLyceumRules.Final))return(InvalidType,null);
        var now=NowMs;var day=Clock.DayIndex(now);
        // Only the paper of today's day type (ContestInvalidPaperType, as local-lyceum-v1 for weekend papers on daily days).
        if(type!=TypeOf(day))return(InvalidType,null);
        var contest=Rules.Contest(type);
        long start=now;
        if(contest is null)
        {
            if(now<OpenMs(day) || now>=CloseMs(day))return(NotStartTimeGap,null);
        }
        else
        {
            if(type==LocalLyceumRules.Final && !FinalAllowed(character,day))return(NotStartDayType,null);
            // Entry from PreWait before the round start (client state ShowCountdown) until the round ends.
            if(Round(character,day,type) is not { } round || now<round.Start-contest.PreWait*1000 || now>=round.End)return(NotStartTimeGap,null);
            start=round.Start;
        }
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 AND account_id=$2",character,account) is not long)throw new UnauthorizedAccessException("Foreign lyceum paper");
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519401,$1)",checked((int)character));
        if(Read(db,tx,character,day,type) is not null){tx.Rollback();return(AlreadyStarted,null);}
        var questions=Rules.Pick(character,day,type);
        var help=contest?.HelpCredit??Rules.HelpCredit;
        var paper=new LocalLyceumPaper(character,day,questions,new int[questions.Length],new int[questions.Length],help,0,1,start,0,false,type);
        Exec(db,tx,"""
            INSERT INTO local_lyceum_v1_papers(character_id,day,account_id,questions,answers,tags,help_credit,right_count,status,start_ms,updated_ms,paper_type)
            VALUES($1,$2,$3,$4::jsonb,$5::jsonb,$6::jsonb,$7,0,1,$8,$9,$10)
            """,character,day,account,JsonSerializer.Serialize(questions,Json),JsonSerializer.Serialize(paper.Answers),JsonSerializer.Serialize(paper.Tags),paper.HelpCredit,start,now,type);
        tx.Commit();
        if(contest is null)Log("Lyceum daily started: day "+day+", type CTNormal, character "+character+", questions "+questions.Length);
        else Log("Lyceum contest started: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+", questions "+questions.Length+", round "+Utc(start)+"-"+
            Utc(start+contest.TimeLimit*1000)+" UTC"+(TestRounds(day)?" (test round, override "+Settings.TodayOverride+")":"")+", pass "+contest.PassPoints+" points");
        // Test aid (test rounds only): the correct answer text and the client's own answer window of every question. The display order is
        // client-random: ExaminationV2Handler.GetShowIndex (proto 34) draws ShowIndex 1..4 per question id, and
        // UIObjectImperialExamTestPanel_1078.GetShowIndex (proto 10) rotates the options by it (954 Answer = server option, mapped back),
        // so the server cannot know the on-screen slot (client test inst200-002: clicks on the server position hit 3/10).
        // (ExaminationV2Handler.SetQuestionTimes: question i from round start + sum of Limit+ShowTime before it, open Limit seconds;
        // Limit1..4/Waittime are client table values, the server cannot lengthen them).
        if(contest is not null && TestRounds(day))
        {
            var at=start;
            for(var i=0;i<questions.Length;i++)
            {
                var limit=contest.Limit(i+1);
                var text=Rules.Texts.TryGetValue(questions[i].Id,out var qt)?qt:null;
                var answerText=text is not null && questions[i].Solution is >=1 and <=4?text.Options[questions[i].Solution-1]:"";
                Log("Lyceum question "+(i+1)+": correct text \""+answerText+"\" (server option "+questions[i].Solution+"; the client shows the options rotated by a random ShowIndex), window "+
                    Utc(at)+"-"+Utc(at+(limit-1)*1000)+" UTC ("+limit+" s), question \""+(text?.Question??"")+"\", id "+questions[i].Id);
                at+=(limit+contest.ShowTime)*1000;
            }
        }
        return(Ok,paper);
    }

    // ---------------------------------------------------------------- answer (954) and help (956)
    public LocalLyceumAnswer Answer(long account,long character,int type,int questionId,int answer)
    {
        if(type is not (LocalLyceumRules.Normal or LocalLyceumRules.Supper or LocalLyceumRules.Final))return new(InvalidType);
        var weekend=type!=LocalLyceumRules.Normal;
        // Weekend papers: the client itself sends Answer -1 when a question's time ran out (RefreshFinalQuestion).
        if(weekend?answer is not (-1 or (>=1 and <=4)):answer is <1 or >4)return new(BadParam);
        var now=NowMs;var day=Clock.DayIndex(now);
        LocalLyceumPaper? result=null;var index=0;LocalLoot[] fresh=[];int before=0;
        // One booking: the answer and the newly reached threshold loots commit together (ledger key per threshold).
        var granted=Rewards.Grant(account,character,Source,weekend?Key(day,type,"q"+questionId.ToString(CultureInfo.InvariantCulture)):
            "d"+day.ToString(CultureInfo.InvariantCulture)+":q"+questionId.ToString(CultureInfo.InvariantCulture),[],null,(db,tx)=>
        {
            var p=Read(db,tx,character,day,type,true)??throw new LocalRewardDenied("not-activated");
            p=Close(db,tx,p,now);
            if(p.Status!=1)throw new LocalRewardDenied("closed");
            var answers=(int[])p.Answers.Clone();var tags=(int[])p.Tags.Clone();
            if(weekend)
            {
                // Questions run by time for everybody (ExaminationV2Handler GetQuestionByTime): any open question of the round;
                // earlier open questions count as skipped (-1, wrong). Own rule: no per-question time check on the server.
                if(now<p.StartMs)throw new LocalRewardDenied("too-early");
                index=Array.FindIndex(p.Questions,q=>q.Id==questionId);
                if(index<0 || p.Answers[index]!=0)throw new LocalRewardDenied("question-mismatch");
                for(var i=0;i<index;i++)if(answers[i]==0)answers[i]=-1;
            }
            else
            {
                index=p.CurIdx;
                if(index>=p.Questions.Length || p.Questions[index].Id!=questionId)throw new LocalRewardDenied("question-mismatch");
            }
            before=Points(p);
            answers[index]=answer;tags[index]=1;
            var right=Enumerable.Range(0,answers.Length).Count(i=>answers[i]==p.Questions[i].Solution);
            var done=index+1>=p.Questions.Length;
            result=p with{Answers=answers,Tags=tags,Right=right,Status=done?2:1,FinishMs=done?now:0};
            Write(db,tx,result,now);
        },weekend?(object)new{rule=Settings.Revision,type,question=questionId,answer}:new{rule=Settings.Revision,question=questionId,answer});
        if(!granted.Success)return new(granted.Reason switch{"not-activated"=>NotActivated,"closed"=>PaperClosed,"question-mismatch"=>QuestionMismatch,"too-early"=>NotStartTimeGap,_=>BadParam});
        if(granted.Replayed)return new(QuestionMismatch);
        var paper=result!;
        if(weekend && TestRounds(day))
            Log("Lyceum answer: question "+(index+1)+", answer "+answer+" (server option, already mapped back from the display), correct "+paper.Questions[index].Solution+
                (answer==paper.Questions[index].Solution?" (right)":" (wrong)")+", +"+((now-paper.StartMs)/1000)+" s after round start");
        // Threshold loots newly reached by this answer (each threshold once per day and paper type).
        var after=Points(paper);LocalRewardResult reward=granted;
        foreach(var t in Rules.ThresholdsOf(type).Where(t=>t.Points>before && t.Points<=after))
        {
            var loots=t.Loots.Where(Rewards.Admitted).ToArray();
            if(loots.Length==0)continue;
            var key=weekend?Key(day,type,"p"+t.Points.ToString(CultureInfo.InvariantCulture)):"d"+day.ToString(CultureInfo.InvariantCulture)+":p"+t.Points.ToString(CultureInfo.InvariantCulture);
            var g=Rewards.Grant(account,character,Source,key,loots,meta:weekend?(object)new{rule=Settings.Revision,type,points=t.Points}:new{rule=Settings.Revision,points=t.Points});
            if(g.Success && !g.Replayed){fresh=fresh.Concat(loots).ToArray();reward=new(true,g.Reason,reward.Resources.Concat(g.Resources).ToArray(),Math.Max(reward.ItemEventId,g.ItemEventId),false,g.LedgerId);}
        }
        LocalLoot[]? acc=null;
        if(paper.Status==2)
        {
            acc=Reached(after,type);
            var pass=Rules.Contest(type)?.PassPoints;
            Log("Lyceum paper finished: day "+day+", type "+LocalLyceumRules.Name(type)+", character "+character+", right "+paper.Right+"/"+paper.Questions.Length+", points "+after+
                (pass is int p?", pass "+p+" -> "+(after>=p?"victory window ImperialExamVictory2_1078":"fail window ImperialExamFailPop2_1078"):
                    ", "+(acc.Length>0?"victory window (AccLoots)":"fail window (no AccLoots)"))+", AccLoots "+acc.Length);
        }
        // Daily: AccLoots only when a threshold was reached (else the failure popup). Weekend: always at the end (client: AccLoots
        // present -> ImperialExamVictory2_1078 at >= 60/80 points, else ImperialExamFailPop2_1078; without AccLoots the old
        // ImperialExamFailPop).
        return new(Ok,paper,index,fresh,acc is {Length:>0} || (acc is not null && weekend)?acc:null,reward);
    }
    public LocalLyceumAnswer Help(long account,long character,int type,int questionId)
    {
        if(type is not (LocalLyceumRules.Normal or LocalLyceumRules.Supper or LocalLyceumRules.Final))return new(InvalidType);
        var now=NowMs;var day=Clock.DayIndex(now);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519401,$1)",checked((int)character));
        var p=Read(db,tx,character,day,type,true);
        if(p is null){tx.Rollback();return new(NotActivated);}
        p=Close(db,tx,p,now);
        if(p.Status!=1){tx.Commit();return new(PaperClosed);}
        var index=type==LocalLyceumRules.Normal?p.CurIdx:Array.FindIndex(p.Questions,q=>q.Id==questionId);
        if(index<0 || index>=p.Questions.Length || p.Questions[index].Id!=questionId || p.Answers[index]!=0){tx.Rollback();return new(QuestionMismatch);}
        if(p.HelpCredit<=0 || p.Tags[index]==2){tx.Rollback();return new(NoHelpCredit);}
        var tags=(int[])p.Tags.Clone();tags[index]=2;
        var helped=p with{Tags=tags,HelpCredit=p.HelpCredit-1};
        Write(db,tx,helped,now);tx.Commit();
        return new(Ok,helped,index);
    }
    public bool MarkRankShown(long character,long day,int type=LocalLyceumRules.Normal)
    {
        using var db=_data.OpenConnection();
        return Exec(db,null,"UPDATE local_lyceum_v1_papers SET rank_shown=true WHERE character_id=$1 AND day=$2 AND paper_type=$3 AND status=2 AND NOT rank_shown",character,day,type)==1;
    }

    // ---------------------------------------------------------------- ranking, stats, history
    public LocalLyceumRankRow[] Ranking(long day,int limit,int type=LocalLyceumRules.Normal)
    {
        using var db=_data.OpenConnection();
        var rows=new List<LocalLyceumRankRow>();
        using(var c=Cmd(db,null,"""
            SELECT p.character_id,coalesce(c.name,''),coalesce(c.civilization,1),p.right_count,p.start_ms,p.finish_ms
            FROM local_lyceum_v1_papers p JOIN characters c ON c.id=p.character_id
            WHERE p.day=$1 AND p.paper_type=$3 AND (p.status=2 OR p.finish_ms>0) ORDER BY p.right_count DESC,(p.finish_ms-p.start_ms) ASC,p.finish_ms ASC,p.character_id ASC LIMIT $2
            """,day,limit,type))
        using(var r=c.ExecuteReader())
            while(r.Read())
            {
                var ch=r.GetInt64(0);
                rows.Add(new(ch,r.GetString(1),LocalAvatar.Of(ch,LocalAvatar.ForCivilization(Math.Max(1,Convert.ToInt32(r.GetValue(2),CultureInfo.InvariantCulture)))),"",
                    r.GetInt32(3)*Rules.PointsPerQuestion(type),Math.Max(0,(r.GetInt64(5)-r.GetInt64(4))/1000),0));
            }
        return rows.Select((x,i)=>x with{Abbr=Abbr(x.Character),Gem=i<Settings.RankGems.Length?Settings.RankGems[i]:0}).ToArray();
    }
    private string Abbr(long character)
    {
        try{return Alliances?.Player(character)?.AllianceAbbr??"";}
        catch(Exception error) when(error is NpgsqlException or InvalidDataException){return "";}
    }
    // Pass: daily NormalPassLine 8 right answers (ExaminationV2Data), weekend PassPoints (examination_const).
    public (int Total,int Pass) Stats(long day,int type=LocalLyceumRules.Normal)
    {
        using var db=_data.OpenConnection();
        var passRight=Rules.Contest(type) is { } c?(c.PassPoints+c.PointsPerQuestion-1)/c.PointsPerQuestion:8;
        var total=Convert.ToInt32(Scalar(db,null,"SELECT count(*) FROM local_lyceum_v1_papers WHERE day=$1 AND paper_type=$2",day,type),CultureInfo.InvariantCulture);
        var pass=Convert.ToInt32(Scalar(db,null,"SELECT count(*) FROM local_lyceum_v1_papers WHERE day=$1 AND paper_type=$2 AND right_count>=$3",day,type,passRight),CultureInfo.InvariantCulture);
        return(total,pass);
    }
    // ApiContestGetOptionNumsV2Req 971: how many players chose each option of question Index (1-based) of today's paper type.
    public int[] OptionNums(long day,int type,int index1)
    {
        var counts=new int[4];
        if(index1<1)return counts;
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT (answers->>($3::int-1))::int,count(*) FROM local_lyceum_v1_papers WHERE day=$1 AND paper_type=$2 AND jsonb_array_length(answers)>=$3 GROUP BY 1",day,type,index1);
        using var r=c.ExecuteReader();
        while(r.Read())if(!r.IsDBNull(0) && r.GetInt32(0) is >=1 and <=4 and var option)counts[option-1]=Convert.ToInt32(r.GetInt64(1));
        return counts;
    }
    public LocalLyceumPaper[] Week(long character,long fromDay,long toDay)
    {
        using var db=_data.OpenConnection();
        var keys=new List<(long Day,int Type)>();
        using(var c=Cmd(db,null,"SELECT day,paper_type FROM local_lyceum_v1_papers WHERE character_id=$1 AND day BETWEEN $2 AND $3 ORDER BY day,paper_type",character,fromDay,toDay))
        using(var r=c.ExecuteReader())while(r.Read())keys.Add((r.GetInt64(0),r.GetInt32(1)));
        return keys.Select(k=>Paper(character,k.Day,k.Type)).Where(p=>p is not null).Select(p=>p!).ToArray();
    }
    private static string RankKey(long day,int type)=>"d"+day.ToString(CultureInfo.InvariantCulture)+(type==LocalLyceumRules.Normal?"":":t"+type.ToString(CultureInfo.InvariantCulture));
    public long RankGem(long character,long day)
    {
        long sum=0;
        foreach(var type in new[]{LocalLyceumRules.Normal,LocalLyceumRules.Supper,LocalLyceumRules.Final})
            if(Rewards.Exists(character,RankSource,RankKey(day,type)))
                sum+=Rewards.Rows(character,RankSource,RankKey(day,type)).Where(r=>r.Key==RankKey(day,type)).SelectMany(r=>r.Gains).Where(l=>l.Type==1 && l.SubType==5).Sum(l=>l.Value);
        return sum;
    }

    // Rank gems of the previous day, paid lazily (own rule): once per day at the first Lyceum access after 00:00 UTC; one ranking
    // per paper type of that day (daily ledger key d<day>, weekend d<day>:t<type>).
    public void Settle()
    {
        var today=Today;
        long last;
        using(var db=_data.OpenConnection())last=Scalar(db,null,"SELECT value FROM local_lyceum_v1_meta WHERE key='rank'") as long? ?? today-1;
        if(last>=today-1)return;
        var day=today-1;
        foreach(var type in new[]{LocalLyceumRules.Normal,LocalLyceumRules.Supper,LocalLyceumRules.Final})
        {
            var ranking=Settings.RankGems.Length==0?[]:Ranking(day,Settings.RankGems.Length,type);
            foreach(var row in ranking.Where(r=>r.Gem>0))
            {
                try
                {
                    using var db=_data.OpenConnection();
                    var account=Scalar(db,null,"SELECT account_id FROM characters WHERE id=$1",row.Character) as long?;
                    if(account is long a)Rewards.Grant(a,row.Character,RankSource,RankKey(day,type),[new LocalLoot(1,5,row.Gem)],meta:new{rule=Settings.Revision,day,type});
                }
                catch(Exception error) when(error is NpgsqlException or InvalidDataException or UnauthorizedAccessException){}
            }
        }
        using(var db=_data.OpenConnection())Exec(db,null,"UPDATE local_lyceum_v1_meta SET value=$1 WHERE key='rank' AND value<$1",day);
    }

    internal static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Cmd(db,tx,sql,args);
    internal static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Scalar(db,tx,sql,args);
    internal static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)=>LocalRewardGranter.Exec(db,tx,sql,args);
}

// Own question catalogue of local-lyceum-v1 (German, the language of the tested client). Source rows: question, correct
// answer first, three wrong answers. The option order shown is a fixed permutation per question id (so the correct
// answer is not always A); Solution = 1-based position of the correct answer in that order.
public static class LocalLyceumCatalog
{
    public const int FirstId=900001;
    private static readonly string[][] Rows=
    [
        ["In welchem Land steht die Chinesische Mauer?","China","Japan","Korea","Mongolei"],
        ["Wer war der erste römische Kaiser?","Augustus","Julius Caesar","Nero","Trajan"],
        ["Welcher Feldherr überquerte mit Kriegselefanten die Alpen?","Hannibal","Scipio","Alexander der Große","Attila"],
        ["In welchem Jahr eroberten die Osmanen Konstantinopel?","1453","1492","1204","1517"],
        ["Welche Stadt war die Hauptstadt des Byzantinischen Reiches?","Konstantinopel","Athen","Antiochia","Alexandria"],
        ["Wer gründete das Mongolische Reich?","Dschingis Khan","Kublai Khan","Timur","Attila"],
        ["Welche Schlacht gewann Wilhelm der Eroberer im Jahr 1066?","Hastings","Azincourt","Crécy","Bannockburn"],
        ["Wer befreite 1429 die belagerte Stadt Orléans?","Jeanne d'Arc","Eleonore von Aquitanien","Katharina von Medici","Isabella von Kastilien"],
        ["Für welchen Pharao wurde die größte Pyramide von Gizeh gebaut?","Cheops","Ramses II.","Tutanchamun","Echnaton"],
        ["Wie heißt der sagenhafte König der Tafelrunde?","Artus","Richard Löwenherz","Alfred der Große","Harald Blauzahn"],
        ["In welchem heutigen Land lag die Stadt Karthago?","Tunesien","Libyen","Ägypten","Marokko"],
        ["Wer war der Lehrer Alexanders des Großen?","Aristoteles","Platon","Sokrates","Pythagoras"],
        ["Welcher Herrscher wurde im Jahr 800 in Rom zum Kaiser gekrönt?","Karl der Große","Otto I.","Friedrich Barbarossa","Heinrich IV."],
        ["Welche Seemacht besiegte 1588 die spanische Armada?","England","Frankreich","Niederlande","Portugal"],
        ["Wie heißt die heutige Hauptstadt Japans?","Tokio","Kyoto","Osaka","Nara"],
        ["Wer einte Japan nach der Schlacht von Sekigahara (1600)?","Tokugawa Ieyasu","Oda Nobunaga","Toyotomi Hideyoshi","Minamoto no Yoritomo"],
        ["Welcher koreanische Admiral wurde durch seine Schildkrötenschiffe berühmt?","Yi Sun-sin","Gwanggaeto","Sejong","Eulji Mundeok"],
        ["Unter welchem König entstand das koreanische Alphabet Hangul?","Sejong der Große","Gwanggaeto der Große","Taejo","Jumong"],
        ["Welches Volk fuhr mit Drachenbooten (Langschiffen) über die Nordsee?","Wikinger","Römer","Mauren","Hunnen"],
        ["Welcher Wikinger soll als Erster Nordamerika erreicht haben?","Leif Eriksson","Ragnar Lodbrok","Harald Hardrada","Erik Blutaxt"],
        ["Wer schrieb 'Die Kunst des Krieges'?","Sunzi","Konfuzius","Laozi","Cao Cao"],
        ["Welcher chinesische Kaiser ließ die Terrakotta-Armee anlegen?","Qin Shihuangdi","Kaiser Wu von Han","Taizong von Tang","Yongle"],
        ["Welcher Fluss fließt durch Ägypten?","Nil","Euphrat","Tigris","Indus"],
        ["Zwischen welchen Flüssen lag Mesopotamien?","Euphrat und Tigris","Nil und Jordan","Indus und Ganges","Donau und Rhein"],
        ["Welche römische Stadt wurde 79 n. Chr. vom Vesuv verschüttet?","Pompeji","Ostia","Capua","Neapel"],
        ["Wie viele Spartaner kämpften der Überlieferung nach bei den Thermopylen?","300","100","500","1000"],
        ["Welcher Sultan eroberte Konstantinopel?","Mehmed II.","Süleyman I.","Selim I.","Osman I."],
        ["Welcher Sultan eroberte 1187 Jerusalem?","Saladin","Baibars","Mehmed II.","Harun ar-Raschid"],
        ["Welcher englische König trug den Beinamen 'Löwenherz'?","Richard I.","Johann Ohneland","Heinrich II.","Eduard I."],
        ["Welches Bauwerk ließ Shah Jahan für seine Frau errichten?","Taj Mahal","Alhambra","Hagia Sophia","Angkor Wat"],
        ["In welcher Stadt steht die Hagia Sophia?","Istanbul","Athen","Rom","Kairo"],
        ["Welche Waffe war typisch für englische Bogenschützen des Mittelalters?","Langbogen","Armbrust","Katana","Pike"],
        ["Wie heißt das Schwert der Samurai?","Katana","Gladius","Krummsäbel","Rapier"],
        ["Wie hieß die Hauptstadt des Aztekenreiches?","Tenochtitlan","Cusco","Chichén Itzá","Teotihuacán"],
        ["Welcher Spanier eroberte das Aztekenreich?","Hernán Cortés","Francisco Pizarro","Christoph Kolumbus","Ferdinand Magellan"],
        ["Welche Stadt war die Hauptstadt des Inkareiches?","Cusco","Lima","Quito","Machu Picchu"],
        ["Welcher Kaiser ließ in Britannien einen Grenzwall bauen?","Hadrian","Trajan","Augustus","Konstantin"],
        ["Welcher Rohstoff wird in Rise of Kingdoms auf Farmen erzeugt?","Nahrung","Holz","Stein","Gold"],
        ["Welche Truppenart ist in Rise of Kingdoms stark gegen Bogenschützen?","Kavallerie","Infanterie","Belagerung","Späher"],
        ["Welche Truppenart ist in Rise of Kingdoms stark gegen Kavallerie?","Infanterie","Bogenschützen","Belagerung","Späher"],
        ["Welche Truppenart ist in Rise of Kingdoms stark gegen Infanterie?","Bogenschützen","Kavallerie","Belagerung","Späher"],
        ["Welches Gebäude bestimmt in Rise of Kingdoms die Stufe deiner Stadt?","Rathaus","Kaserne","Akademie","Taverne"],
        ["Wo rekrutierst du in Rise of Kingdoms neue Kommandanten?","Taverne","Akademie","Lazarett","Handelsposten"],
        ["Wo werden in Rise of Kingdoms verwundete Truppen geheilt?","Lazarett","Kaserne","Lagerhaus","Wachturm"],
        ["Welches der sieben Weltwunder stand in Alexandria?","Der Leuchtturm (Pharos)","Die Hängenden Gärten","Der Koloss","Das Mausoleum"],
        ["Welcher griechische Held vor Troja war nur an der Ferse verwundbar?","Achilles","Odysseus","Hektor","Ajax"],
        ["Wer führte die Franken 732 in der Schlacht von Tours und Poitiers?","Karl Martell","Karl der Große","Pippin der Jüngere","Chlodwig I."],
        ["Welche Königin regierte das Palmyrenische Reich?","Zenobia","Kleopatra","Boudicca","Theodora"],
        ["Welche Königin führte einen Aufstand der Icener gegen Rom an?","Boudicca","Zenobia","Kleopatra","Mathilde"],
        ["Welcher preußische König wurde 'der Große' genannt?","Friedrich II.","Wilhelm I.","Friedrich Wilhelm I.","Friedrich III."]
    ];
    public static IReadOnlyDictionary<int,LocalLyceumText> Build()
    {
        var result=new Dictionary<int,LocalLyceumText>();
        for(var i=0;i<Rows.Length;i++)
        {
            var id=FirstId+i;var row=Rows[i];
            // Fixed permutation per id: the correct answer lands on position id mod 4.
            var correctAt=id%4;
            var wrong=row.Skip(2).ToList();
            var options=new string[4];
            for(int pos=0,w=0;pos<4;pos++)options[pos]=pos==correctAt?row[1]:wrong[w++];
            result[id]=new LocalLyceumText(id,row[0],options,correctAt+1);
        }
        return result;
    }
}
