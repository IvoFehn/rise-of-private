using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-mini-pass-v1 (docs/local-rules/achievements.md, "Mini-Pässe"): the Beginner pass (mini task type 11,
// client BeginnerBattlePassHandler, fake event "BeginnerBattlePass" / UIType NewBieBP). The client shows it only after the
// server pushed ApiMiniTaskNtf (9851) {Typ 11, Time{StartTime, EndTime}} with EndTime in the future (CheckAndUpdateEvent);
// levels 1..Top_level (15) with Lv_experience (2) from common_task_system_Const; the original task/level tables have no rows
// for type 11, so experience and rewards are own rules:
//  - season: 7 days (Continuous_Day) from the first login with the rule on (stored per character), SeasonId 1;
//  - experience since the season start: 2 per login day + 1 per barbarian battle won + 1 per 50 trained units
//    + 1 per 20 000 collected/gathered resources (progress journal), at most (Top_level - 1) x Lv_experience;
//  - rewards: the free ladder below (one FreeLoot per level, no paid part; PayType 1 = free);
//  - claims: 9852 {Typ 11, Level (0 = all reached), RewardType} -> items/resources, then ApiMiniTaskGetLevelRewardAck;
//    claim rows "bp:mini11:<start>:free:<level>" in local_progress_v1_claims (paid exactly once).
public sealed record LocalMiniPassView(int Typ,long StartMs,long EndMs,long Exp,int Level,long LevelExp,LocalPassLevel[] Levels);

public sealed record LocalMiniPassSettings(bool Enabled,string Revision)
{
    public const string RevisionName="local-mini-pass-v1";
    public static LocalMiniPassSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalMiniPassSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("miniPass",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation")))
            throw new InvalidDataException("Exact miniPass settings required");
        if(e.GetProperty("revision").GetString()!=RevisionName)throw new InvalidDataException("miniPass.revision must be "+RevisionName);
        return e.GetProperty("enabled").GetBoolean()?new(true,RevisionName):null;
    }
}

public sealed partial class LocalProgressStore
{
    public const int MiniBeginner=11;
    public const int MiniTop=15,MiniLevelExp=2,MiniDays=7;
    // Own free reward ladder of the Beginner pass (Type 1 = resource 1 food .. 5 gems, Type 2 = items_items ID).
    public static readonly LocalProgressLoot[] MiniLadder=
    [
        new(1,1,20000),new(1,2,20000),new(2,35,3),new(2,36,1),new(2,124,1),new(1,3,15000),new(2,36,2),new(1,4,10000),
        new(2,37,1),new(1,5,100),new(2,36,3),new(2,124,2),new(2,38,1),new(2,37,2),new(1,5,200)
    ];
    public bool MiniPassEnabled {get;init;}=LocalMiniPassSettings.Current is not null;
    private void InstallMini(NpgsqlConnection db,NpgsqlTransaction tx)=>Exec(db,tx,"""
        CREATE TABLE IF NOT EXISTS local_mini_pass_v1(
          character_id bigint NOT NULL REFERENCES characters(id),typ integer NOT NULL,start_ms bigint NOT NULL,
          revision text NOT NULL,PRIMARY KEY(character_id,typ));
        """);

    public LocalMiniPassView? MiniPass(long account,long character)
    {
        if(!MiniPassEnabled)return null;
        var now=NowMs;Journal.Import(character);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owned(db,tx,account,character);
        var view=MiniView(db,tx,character,now);
        tx.Commit();
        return view;
    }
    private LocalMiniPassView? MiniView(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        InstallMini(db,tx);
        Exec(db,tx,"INSERT INTO local_mini_pass_v1(character_id,typ,start_ms,revision) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",
            character,MiniBeginner,now,LocalMiniPassSettings.RevisionName);
        var start=(long)Scalar(db,tx,"SELECT start_ms FROM local_mini_pass_v1 WHERE character_id=$1 AND typ=$2",character,MiniBeginner)!;
        var end=start+MiniDays*86_400_000L;
        if(now>=end)return null;
        long Sum(string kind)=>Journal.Sum(db,tx,character,kind,null,start,end);
        var exp=Math.Min((MiniTop-1)*MiniLevelExp,2*Sum(LocalProgressKinds.LoginDay)+Sum(LocalProgressKinds.BarbarianKill)+Sum(LocalProgressKinds.TrainUnits)/50+
            (Sum(LocalProgressKinds.CollectResource)+Sum(LocalProgressKinds.GatherResource))/20000);
        var level=(int)Math.Min(MiniTop,1+exp/MiniLevelExp);
        var levelExp=level>=MiniTop?0:exp%MiniLevelExp;
        var prefix=MiniPrefix(start);
        var claimed=ClaimKeys(db,tx,character,prefix);
        var levels=Enumerable.Range(1,MiniTop).Select(l=>new LocalPassLevel(l,MiniLadder[l-1],[],claimed.Contains(prefix+"free:"+Text(l)),false)).ToArray();
        return new(MiniBeginner,start,end,exp,level,levelExp,levels);
    }
    private static string MiniPrefix(long start)=>"bp:mini11:"+start.ToString(CultureInfo.InvariantCulture)+":";

    // API 9852 {Typ, Level (0 = all reached), RewardType (0 all, 1 free, 2 pay)}.
    public LocalProgressGrant ClaimMiniLevels(long account,long character,int typ,int level,int rewardType,bool itemsDeliverable)
    {
        if(!MiniPassEnabled || typ!=MiniBeginner)return LocalProgressGrant.Deny("mini-pass-type");
        var now=NowMs;Journal.Import(character);
        return Grant(account,character,itemsDeliverable,(db,tx)=>
        {
            if(MiniView(db,tx,character,now) is not { } view)return("mini-pass-ended",[]);
            if(rewardType is <0 or >2 || level<0 || level>view.Level)return("level-not-reached",[]);
            if(rewardType==2)return("no-paid-mini-pass",[]);
            var prefix=MiniPrefix(view.StartMs);
            var entries=view.Levels.Where(l=>(level==0?l.Level<=view.Level:l.Level==level) && !l.FreeGet && l.Free is not null)
                .Select(l=>new LocalProgressClaimEntry(prefix+"free:"+Text(l.Level),[l.Free!])).ToArray();
            return entries.Length==0?("nothing-to-claim",[]):(null,entries);
        });
    }
}
