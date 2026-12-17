using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rule local-ark-v1 (docs/local-rules/ark-of-osiris.md): Ark of Osiris registration cycle of the original
// AsBattleFieldHandler / UIObjectGVGApply / UIObjectGVGCreateTeamPopUp / UIObjectGVGMemberManage / UIObjectGVGTimeSelection:
// alliance team (members, reserves, commanders), enrolment into a battle slot, matching (two local alliances or a bot side),
// result by own rule after the slot, rewards (rewards_Rewards groups of alliancebattle_const) and history.
// Battlefield map: LocalArkBattlefield (local-ark-battlefield-v1) adds Room.Dungeon while a slot runs; without it the Room has
// no Dungeon session and the client's "enter battle" returns silently (AsBattleFieldMgr.EnterBattleField).
// Original contract 1.1.12.20:
//  3100 AsBattleInfoReq -> 3101 AsBattleInfoAck{Code,StartTime,EndTime,EnrollInfo[],Room[],BattleCfg[],Status,EnrollStTm,EnrollEndTm,
//       WarStTm,WarEndTm,MapId,...}; DealBattleInfo/BuildBattleProgress (Status PREVIEW -1/ENROLL 0/MATCH 1/START 2; EnrollInfo[i]
//       and Room[i] belong to team i; EnrollInfo.State 2/3 = match failed; Room needs AsInfos with IsBlue).
//  3102 AsBattleEnrollReq{Slot,Idx} and 3103 AsBattleUpdateMembersReq{AllMembers[{Idx,Members,Reserves,Commander}],Enrolled}
//       -> CommAck, the client refreshes with 3100. 3410 AsBattleDeleteSubReq{AllianceId,Idx}. 3104 AsBattleHistoryReq -> 3105.
//  3120 AsBattleAsMemberInfoListReq -> 3121 ABAsMemberInfoListAck{code,AllianceId,Full,Members[]} (member selection page).
//  BattleMenu id 6 (GVGApply); UIObjectGVGEntranceNew.EnterGVGApplyMenu: City Hall >= 16 (join_lv_limit).
//  AllianceHandler.CheckOfficerPermission: grade above Lv4 or a title; UIObjectGVGCreateTeamPopUp.EnrollTeam: officers+members
//  >= LeagueB_limit (15) client-side.
public sealed record LocalArkSettings(string Revision,DateTimeOffset Anchor,int CycleMinutes,int EnrollMinutes,int MatchMinutes,
    int[] SlotOffsetsMinutes,int BattleMinutes,bool BotOpponent,double BotStrength,int MinHall)
{
    public static LocalArkSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalArkSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("arkOfOsiris",out var a) || !a.GetProperty("enabled").GetBoolean())return null;
        var revision=a.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-ark-",StringComparison.Ordinal))throw new InvalidDataException("arkOfOsiris.revision must start with local-ark-");
        var anchor=DateTimeOffset.Parse(a.GetProperty("anchorUtc").GetString()??"",CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal);
        var offsets=a.GetProperty("slotOffsetsMinutes").EnumerateArray().Select(x=>x.GetInt32()).ToArray();
        var s=new LocalArkSettings(revision,anchor,a.GetProperty("cycleMinutes").GetInt32(),a.GetProperty("enrollMinutes").GetInt32(),
            a.GetProperty("matchMinutes").GetInt32(),offsets,a.GetProperty("battleMinutes").GetInt32(),a.GetProperty("botOpponent").GetBoolean(),
            a.GetProperty("botStrength").GetDouble(),a.TryGetProperty("minHall",out var mh)?mh.GetInt32():16);
        if(s.EnrollMinutes<1 || s.MatchMinutes<1 || s.BattleMinutes<1 || offsets.Length is <1 or >16 || offsets.Any(o=>o<0) ||
           s.BotStrength is <=0 or >10 || s.CycleMinutes<s.EnrollMinutes+s.MatchMinutes+offsets.Max()+s.BattleMinutes)
            throw new InvalidDataException("arkOfOsiris schedule invalid (cycle must hold enrolment, matching and every slot)");
        return s;
    }
}

public sealed record LocalArkSchedule(long CycleStart,long EnrollEnd,long WarStart,long[] SlotStarts,long BattleMs,long CycleEnd)
{
    public int Status(long now)=>now<EnrollEnd?0:now<WarStart?1:2; // AsBattleFieldData SERVER_STATUS_*
    public long SlotEnd(int slot)=>SlotStarts[slot-1]+BattleMs;
    public long WarEnd=>SlotStarts.Max()+BattleMs;
}

public sealed record LocalArkTeam(long Alliance,long Cycle,int Idx,int Slot,long[] Members,long[] Reserves,long[] Commanders,int State,long CreatedBy,long Power)
{
    public int Fighters=>Members.Concat(Commanders).Distinct().Count();
}
// local-ark-teams-v1: BlueIdx/RedIdx = team index (1..3) of each side (a bot side has 1).
public sealed record LocalArkMatch(long Cycle,int Slot,long Blue,long Red,long BluePower,long RedPower,int BlueScore,int RedScore,bool Resolved,long ResultMs,
    int BlueIdx=1,int RedIdx=1)
{
    public int IdxOf(long alliance)=>alliance==Blue?BlueIdx:RedIdx;
}

public static class LocalArkService{public static LocalArkStore? Current{get;set;} public static LocalArkBattlefieldRules? Battlefield{get;set;}}

public sealed class LocalArkStore : IDisposable
{
    public const string Source="local-ark";
    public static readonly int MaxPlayers=30,Substitutes=10,MinTeam=15,WinReward=9111,LoseReward=9112,NoMatchReward=9113;
    public const long BotBase=-1000;
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    private readonly Dictionary<int,LocalLoot[]> _rewards;
    public LocalArkSettings Settings {get;}
    public LocalAllianceStore Alliances {get;}
    public LocalRewardGranter Rewards {get;}
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();

    public LocalArkStore(string connection,LocalArkSettings settings,LocalAllianceStore alliances,LocalRewardGranter rewards,
        Func<string,Dictionary<string,JsonElement>[]> table,TimeProvider? clock=null)
    {
        _data=NpgsqlDataSource.Create(connection);Settings=settings;Alliances=alliances;Rewards=rewards;_clock=clock??TimeProvider.System;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        _rewards=table("rewards_Rewards").GroupBy(r=>I(r,"ID")).Where(g=>g.Key is 9111 or 9112 or 9113)
            .ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),r["Value"].GetInt64())).ToArray());
        if(_rewards.Count!=3)throw new InvalidDataException("Original Ark of Osiris reward groups 9111/9112/9113 missing");
    }
    public void Dispose()=>_data.Dispose();
    public LocalLoot[] RewardGroup(int id)=>_rewards[id];

    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519150)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_ark_v1_teams(
             alliance_id bigint NOT NULL,cycle bigint NOT NULL,idx integer NOT NULL CHECK(idx BETWEEN 1 AND 3),slot integer NOT NULL DEFAULT 0,
             members jsonb NOT NULL,reserves jsonb NOT NULL,commanders jsonb NOT NULL,state integer NOT NULL DEFAULT 0,
             created_by bigint NOT NULL,power bigint NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,PRIMARY KEY(alliance_id,cycle,idx));
            CREATE TABLE IF NOT EXISTS local_ark_v1_matches(
             cycle bigint NOT NULL,slot integer NOT NULL,blue_alliance bigint NOT NULL,red_alliance bigint NOT NULL,
             blue_power bigint NOT NULL,red_power bigint NOT NULL,blue_score integer NOT NULL DEFAULT 0,red_score integer NOT NULL DEFAULT 0,
             resolved boolean NOT NULL DEFAULT false,result_ms bigint NOT NULL DEFAULT 0,PRIMARY KEY(cycle,slot,blue_alliance));
            CREATE TABLE IF NOT EXISTS local_ark_v1_cycles(cycle bigint PRIMARY KEY,matched_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_ark_v1_records(
             cycle bigint NOT NULL,slot integer NOT NULL,character_id bigint NOT NULL,alliance_id bigint NOT NULL,idx integer NOT NULL,won boolean NOT NULL,
             score integer NOT NULL,kills bigint NOT NULL,healing bigint NOT NULL,flag integer NOT NULL,mvp boolean NOT NULL,ended_ms bigint NOT NULL,
             PRIMARY KEY(cycle,slot,character_id));
            """);
        // local-ark-teams-v1 migration: pairings carry the team index of each side; the key includes the blue team index
        // (existing rows are team I = 1).
        Exec(db,tx,"""
            ALTER TABLE local_ark_v1_matches ADD COLUMN IF NOT EXISTS blue_idx integer NOT NULL DEFAULT 1;
            ALTER TABLE local_ark_v1_matches ADD COLUMN IF NOT EXISTS red_idx integer NOT NULL DEFAULT 1;
            DO $$
            BEGIN
              IF NOT EXISTS (SELECT 1 FROM pg_index i JOIN pg_attribute a ON a.attrelid=i.indrelid AND a.attnum=ANY(i.indkey)
                             WHERE i.indrelid='local_ark_v1_matches'::regclass AND i.indisprimary AND a.attname='blue_idx') THEN
                ALTER TABLE local_ark_v1_matches DROP CONSTRAINT IF EXISTS local_ark_v1_matches_pkey;
                ALTER TABLE local_ark_v1_matches ADD CONSTRAINT local_ark_v1_matches_pkey PRIMARY KEY(cycle,slot,blue_alliance,blue_idx);
              END IF;
            END $$;
            """);
        tx.Commit();
    }

    public LocalArkSchedule Schedule(long now)
    {
        var anchor=Settings.Anchor.ToUnixTimeMilliseconds();var cycle=Settings.CycleMinutes*60_000L;
        var start=anchor+(long)Math.Floor((now-anchor)/(double)cycle)*cycle;
        var enrollEnd=start+Settings.EnrollMinutes*60_000L;var war=enrollEnd+Settings.MatchMinutes*60_000L;
        return new(start,enrollEnd,war,Settings.SlotOffsetsMinutes.Select(o=>war+o*60_000L).ToArray(),Settings.BattleMinutes*60_000L,start+cycle);
    }

    // ---------------------------------------------------------------- teams
    public LocalArkTeam[] Teams(long alliance,long cycle)
    {
        using var db=_data.OpenConnection();
        return Teams(db,null,"alliance_id=$1 AND cycle=$2 ORDER BY idx",alliance,cycle);
    }
    private static LocalArkTeam[] Teams(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT alliance_id,cycle,idx,slot,members::text,reserves::text,commanders::text,state,created_by,power FROM local_ark_v1_teams WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalArkTeam>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt32(2),r.GetInt32(3),Ids(r.GetString(4)),Ids(r.GetString(5)),Ids(r.GetString(6)),
            r.GetInt32(7),r.GetInt64(8),r.GetInt64(9)));
        return list.ToArray();
    }
    private static long[] Ids(string json)=>JsonSerializer.Deserialize<long[]>(json)??[];
    public static bool Officer(LocalAllianceMember? m)=>m is not null && (m.Grade>=4 || m.Title>0);
    private long TeamPower(IEnumerable<long> characters)=>characters.Distinct().Sum(c=>Alliances.Player(c)?.Power??0);
    public static long Character(long playerId)=>playerId>1_000_000?playerId-1_000_000:playerId;

    // 3103: save members/reserves/commanders of team Idx (1..3, local-ark-teams-v1). Enrolment phase only, officers only.
    // Team II/III must exist first (3401 AsBattleCreateSubReq) or follow the highest existing team. A player belongs to one team of
    // the alliance per cycle (fighter or reserve).
    public const int MaxTeams=3;
    public int SaveMembers(long character,int idx,long[] members,long[] reserves,long[] commanders)
    {
        var now=NowMs;var s=Schedule(now);
        if(s.Status(now)!=0)return 3064; // DMAllianceBattleForbidApi: only while enrolling
        var me=Alliances.Member(character);
        if(!Officer(me))return 3113; // DMAsBattlePlyNoPermission
        if(idx is <1 or >MaxTeams)return 3114; // DMAsBattleInvalidParam
        // AsBattleFieldHandler.AsBattleUpdateMembersReq appends every commander to Commander AND Members; a player may therefore
        // appear in both lists, but not as fighter and reserve at once.
        var fighters=members.Concat(commanders).Select(Character).Distinct().ToArray();
        var all=fighters.Concat(reserves.Select(Character)).ToArray();
        if(all.Distinct().Count()!=all.Length || reserves.Distinct().Count()!=reserves.Length || fighters.Length>MaxPlayers || reserves.Length>Substitutes)return 3114;
        if(all.Any(c=>Alliances.Member(c)?.Alliance!=me!.Alliance))return 3053; // DMAllianceBattleMemberNotInAlliance
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,me!.Alliance);
        var others=Teams(db,tx,"alliance_id=$1 AND cycle=$2 AND idx<>$3",me.Alliance,s.CycleStart,idx);
        if(idx>1 && !others.Any(o=>o.Idx==idx-1))return 3114; // teams are numbered without gaps
        // Client rule mirrored (UIObjectGVGMemberManage save check): team i needs team i-1 full (Max_player 30).
        if(idx>1 && others.First(o=>o.Idx==idx-1).Fighters<MaxPlayers)return 3096; // DMAllianceMustFull
        var taken=others.SelectMany(o=>o.Members.Concat(o.Commanders).Concat(o.Reserves)).Select(Character).ToHashSet();
        if(all.Any(taken.Contains))return 3114; // one team per player
        var power=TeamPower(members.Concat(commanders).Select(Character));
        Exec(db,tx,"""
            INSERT INTO local_ark_v1_teams(alliance_id,cycle,idx,slot,members,reserves,commanders,state,created_by,power,updated_ms)
            VALUES($1,$2,$3,0,$4::jsonb,$5::jsonb,$6::jsonb,0,$7,$8,$9)
            ON CONFLICT(alliance_id,cycle,idx) DO UPDATE SET members=excluded.members,reserves=excluded.reserves,commanders=excluded.commanders,
              power=excluded.power,updated_ms=excluded.updated_ms
            """,me.Alliance,s.CycleStart,idx,JsonSerializer.Serialize(members.Select(Character).Select(LocalInstanceMaps.PlayerId)),
            JsonSerializer.Serialize(reserves.Select(Character).Select(LocalInstanceMaps.PlayerId)),
            JsonSerializer.Serialize(commanders.Select(Character).Select(LocalInstanceMaps.PlayerId)),character,power,now);
        tx.Commit();return LocalInstanceMaps.CodeOk;
    }
    // 3401 AsBattleCreateSubReq (no fields): the next team (II, then III) as an empty entry; team I is created empty first when
    // it does not exist yet. Enrolment phase, officers only, at most MaxTeams.
    public int CreateSub(long character,out int created)
    {
        created=0;
        var now=NowMs;var s=Schedule(now);
        if(s.Status(now)!=0)return 3064;
        var me=Alliances.Member(character);
        if(!Officer(me))return 3113;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,me!.Alliance);
        var teams=Teams(db,tx,"alliance_id=$1 AND cycle=$2",me.Alliance,s.CycleStart);
        var next=Math.Max(1,teams.Select(t=>t.Idx).DefaultIfEmpty(0).Max())+1;
        if(next>MaxTeams)return 3114;
        // Client rule mirrored (UIObjectGVGCreateTeamPopUp: LC_BATTLEFIELD_EVENT_TEAM_ERROR1): the previous team must be full (30).
        if(teams.FirstOrDefault(t=>t.Idx==next-1) is not {} last || last.Fighters<MaxPlayers)return 3096;
        for(var idx=teams.Any(t=>t.Idx==1)?next:1;idx<=next;idx++)
            Exec(db,tx,"""
                INSERT INTO local_ark_v1_teams(alliance_id,cycle,idx,slot,members,reserves,commanders,state,created_by,power,updated_ms)
                VALUES($1,$2,$3,0,'[]'::jsonb,'[]'::jsonb,'[]'::jsonb,0,$4,0,$5) ON CONFLICT DO NOTHING
                """,me.Alliance,s.CycleStart,idx,character,now);
        tx.Commit();created=next;return LocalInstanceMaps.CodeOk;
    }
    // Minimum fighters to enrol: LeagueB_limit (15) for every team (the client checks the same in UIObjectGVGCreateTeamPopUp.EnrollTeam).
    public int MinFighters(int idx)=>MinTeam;
    // 3102: enrol team Idx into battle slot Slot (1..n of BattleCfg). Several teams of one alliance may share a slot; they are never
    // paired against each other.
    public int Enroll(long character,int idx,int slot)
    {
        var now=NowMs;var s=Schedule(now);
        if(s.Status(now)!=0)return 3064;
        var me=Alliances.Member(character);
        if(!Officer(me))return 3113;
        if(idx is <1 or >MaxTeams || slot<1 || slot>s.SlotStarts.Length)return 3114;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,me!.Alliance);
        var team=Teams(db,tx,"alliance_id=$1 AND cycle=$2 AND idx=$3 FOR UPDATE",me.Alliance,s.CycleStart,idx).SingleOrDefault();
        if(team is null)return 3098; // DMAllianceMustEnroll: create the team (members) first
        if(team.Fighters<MinFighters(idx))return 3096; // DMAllianceMustFull
        // Client rule mirrored (EnrollTeam): team i registers only after team i-1.
        if(idx>1 && Teams(db,tx,"alliance_id=$1 AND cycle=$2 AND idx=$3",me.Alliance,s.CycleStart,idx-1).SingleOrDefault() is not {Slot:>0})return 3098;
        Exec(db,tx,"UPDATE local_ark_v1_teams SET slot=$4,updated_ms=$5 WHERE alliance_id=$1 AND cycle=$2 AND idx=$3",me.Alliance,s.CycleStart,idx,slot,now);
        tx.Commit();return LocalInstanceMaps.CodeOk;
    }
    // 3410: delete team Idx; higher teams move down one index (teams stay numbered I, II, III without gaps; enrolment phase only,
    // so no pairing refers to them yet).
    public int DeleteTeam(long character,int idx)
    {
        var now=NowMs;var s=Schedule(now);
        if(s.Status(now)!=0)return 3064;
        var me=Alliances.Member(character);
        if(!Officer(me))return 3113;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Lock(db,tx,me!.Alliance);
        Exec(db,tx,"DELETE FROM local_ark_v1_teams WHERE alliance_id=$1 AND cycle=$2 AND idx=$3",me.Alliance,s.CycleStart,idx);
        for(var i=idx+1;i<=MaxTeams;i++)
            Exec(db,tx,"UPDATE local_ark_v1_teams SET idx=$4 WHERE alliance_id=$1 AND cycle=$2 AND idx=$3",me.Alliance,s.CycleStart,i,i-1);
        tx.Commit();
        return LocalInstanceMaps.CodeOk;
    }
    // ---------------------------------------------------------------- personal battle records (local-ark-records-v1)
    // One row per fighter on the battlefield and slot, written at the battle end (LocalArkBattlefield); the personal data page
    // (7523 PlayerEgyptStatInfoReq) is computed from them.
    public sealed record Record(long Cycle,int Slot,long Character,long Alliance,int Idx,bool Won,int Score,long Kills,long Healing,int Flag,bool Mvp,long EndedMs);
    public void AddRecords(IEnumerable<Record> records)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        foreach(var r in records)
            Exec(db,tx,"""
                INSERT INTO local_ark_v1_records(cycle,slot,character_id,alliance_id,idx,won,score,kills,healing,flag,mvp,ended_ms)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) ON CONFLICT DO NOTHING
                """,r.Cycle,r.Slot,r.Character,r.Alliance,r.Idx,r.Won,r.Score,r.Kills,r.Healing,r.Flag,r.Mvp,r.EndedMs);
        tx.Commit();
    }
    public Record[] Records(long character)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT cycle,slot,character_id,alliance_id,idx,won,score,kills,healing,flag,mvp,ended_ms FROM local_ark_v1_records WHERE character_id=$1 ORDER BY ended_ms",character);
        using var r=c.ExecuteReader();var list=new List<Record>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3),r.GetInt32(4),r.GetBoolean(5),r.GetInt32(6),r.GetInt64(7),r.GetInt64(8),r.GetInt32(9),r.GetBoolean(10),r.GetInt64(11)));
        return list.ToArray();
    }
    public int EnrolledTeams(long cycle)
    {
        using var db=_data.OpenConnection();
        return Convert.ToInt32(Scalar(db,null,"SELECT count(*) FROM local_ark_v1_teams WHERE cycle=$1 AND slot>0",cycle));
    }
    public Dictionary<int,int> SlotCounts(long cycle)
    {
        using var db=_data.OpenConnection();var d=new Dictionary<int,int>();
        using var c=Cmd(db,null,"SELECT slot,count(*) FROM local_ark_v1_teams WHERE cycle=$1 AND slot>0 GROUP BY slot",cycle);
        using var r=c.ExecuteReader();while(r.Read())d[r.GetInt32(0)]=Convert.ToInt32(r.GetInt64(1));
        return d;
    }

    // ---------------------------------------------------------------- matching and results (lazy, idempotent)
    // Matching (own rule): at war start, the enrolled teams of each slot sorted by power, paired 1-2, 3-4, ...; the higher power
    // is blue. A leftover team gets the bot side (botOpponent) with botStrength x its power, else its state becomes 2 (no match).
    public void Advance(long now)
    {
        var s=Schedule(now);
        if(s.Status(now)>=1)EnsureMatched(s,now);
        foreach(var prev in new[]{Schedule(s.CycleStart-1),s})
            if(prev.Status(now)>=1)ResolveDue(prev,now);
    }
    private void EnsureMatched(LocalArkSchedule s,long now)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519151,$1)",(int)(s.CycleStart/60_000%int.MaxValue));
        if(Scalar(db,tx,"SELECT 1 FROM local_ark_v1_cycles WHERE cycle=$1",s.CycleStart) is not null){tx.Rollback();return;}
        var teams=Teams(db,tx,"cycle=$1 AND slot>0 ORDER BY power DESC,alliance_id",s.CycleStart);
        // local-ark-teams-v1: teams of one alliance are never paired against each other (the next team of another alliance in
        // power order is taken instead).
        foreach(var slot in teams.GroupBy(t=>t.Slot))
        {
            var list=slot.ToList();
            while(list.Count>0)
            {
                var blue=list[0];list.RemoveAt(0);
                var partner=list.FindIndex(o=>o.Alliance!=blue.Alliance);
                if(partner>=0)
                {
                    var red=list[partner];list.RemoveAt(partner);
                    Exec(db,tx,"INSERT INTO local_ark_v1_matches(cycle,slot,blue_alliance,red_alliance,blue_power,red_power,blue_idx,red_idx) VALUES($1,$2,$3,$4,$5,$6,$7,$8)",
                        s.CycleStart,slot.Key,blue.Alliance,red.Alliance,blue.Power,red.Power,blue.Idx,red.Idx);
                }
                else if(Settings.BotOpponent)
                    Exec(db,tx,"INSERT INTO local_ark_v1_matches(cycle,slot,blue_alliance,red_alliance,blue_power,red_power,blue_idx,red_idx) VALUES($1,$2,$3,$4,$5,$6,$7,1)",
                        s.CycleStart,slot.Key,blue.Alliance,BotBase-slot.Key,blue.Power,(long)Math.Round(blue.Power*Settings.BotStrength),blue.Idx);
                else Exec(db,tx,"UPDATE local_ark_v1_teams SET state=2 WHERE alliance_id=$1 AND cycle=$2 AND idx=$3",blue.Alliance,s.CycleStart,blue.Idx);
            }
        }
        Exec(db,tx,"INSERT INTO local_ark_v1_cycles(cycle,matched_ms) VALUES($1,$2)",s.CycleStart,now);
        tx.Commit();
    }
    // Result (own rule) when the slot has ended: score = round(10 000 x own power / both powers) (+500 for the winner); the higher
    // power wins, a tie goes to blue. Rewards: win 9111 / lose 9112 / no match 9113 (alliancebattle_const) once to every member,
    // reserve and commander of the team (bookings through local_reward_ledger, also for offline members).
    // local-ark-battlefield-v2: points of the battlefield of a pairing (null = nobody entered it -> power rule).
    public Func<LocalArkMatch,(int Blue,int Red)?>? FieldScore {get;set;}
    private void ResolveDue(LocalArkSchedule s,long now)
    {
        List<LocalArkMatch> due;
        using(var db=_data.OpenConnection())due=Matches(db,null,"cycle=$1 AND NOT resolved",s.CycleStart).Where(m=>now>=s.SlotEnd(m.Slot)).ToList();
        foreach(var m in due)
        {
            var total=Math.Max(1,m.BluePower+m.RedPower);
            var blueWins=m.BluePower>=m.RedPower;
            var blueScore=(int)Math.Round(10_000.0*m.BluePower/total)+(blueWins?500:0);var redScore=(int)Math.Round(10_000.0*m.RedPower/total)+(blueWins?0:500);
            // local-ark-battlefield-v2: when the battlefield was entered, its points decide (higher wins, tie blue).
            if(FieldScore?.Invoke(m) is { } field){blueScore=field.Blue;redScore=field.Red;blueWins=blueScore>=redScore;}
            using(var db=_data.OpenConnection())
            {
                using var tx=db.BeginTransaction();
                if(Exec(db,tx,"UPDATE local_ark_v1_matches SET blue_score=$4,red_score=$5,resolved=true,result_ms=$6 WHERE cycle=$1 AND slot=$2 AND blue_alliance=$3 AND blue_idx=$7 AND NOT resolved",
                    m.Cycle,m.Slot,m.Blue,blueScore,redScore,s.SlotEnd(m.Slot),m.BlueIdx)!=1){tx.Rollback();continue;}
                tx.Commit();
            }
            GrantTeam(m.Cycle,m.Blue,m.BlueIdx,blueWins?WinReward:LoseReward,TeamKey(m.Cycle,m.Slot,m.BlueIdx));
            if(m.Red>0)GrantTeam(m.Cycle,m.Red,m.RedIdx,blueWins?LoseReward:WinReward,TeamKey(m.Cycle,m.Slot,m.RedIdx));
        }
        // Teams without a match (no bot side): no-match reward once the slot has ended.
        using(var db=_data.OpenConnection())
            foreach(var t in Teams(db,null,"cycle=$1 AND state=2",s.CycleStart).Where(t=>now>=s.SlotEnd(t.Slot)))
                GrantTeam(t.Cycle,t.Alliance,t.Idx,NoMatchReward,TeamKey(t.Cycle,t.Slot,t.Idx)+":nomatch");
    }
    // Reward delivery (own rule): with local-mail-v1 every team member gets a system mail with the reward group as claimable
    // attachment (dedupe key "ark:<cycle>:<slot>:<group>" = exactly one mail per member and result). Original Osiris mail rows
    // (systemmail_systemmail, client keyed by Type/Param): win 73/4 and defeat 73/8 "Commemorative Rewards", no opponent 32/3
    // "No Opponent Found ... compensation". This client has no dedicated Ark result reward template. Without mail the group is
    // booked directly (local_reward_ledger) as before.
    public LocalMailStore? Mail {get;set;}
    public static readonly IReadOnlyDictionary<int,(int Type,int Param)> RewardMail=new Dictionary<int,(int,int)>{[9111]=(73,4),[9112]=(73,8),[9113]=(32,3)};
    public static string MailKey(string key,int group)=>"ark:"+key+":"+group;
    // Team I keeps the key "<cycle>:<slot>"; teams II/III add ":t<idx>" (local-ark-teams-v1).
    public static string TeamKey(long cycle,int slot,int idx)=>idx<=1?$"{cycle}:{slot}":$"{cycle}:{slot}:t{idx}";
    private void GrantTeam(long cycle,long alliance,int idx,int group,string key)
    {
        var team=Teams(alliance,cycle).FirstOrDefault(t=>t.Idx==idx);if(team is null)return;
        foreach(var player in team.Members.Concat(team.Commanders).Concat(team.Reserves).Distinct())
        {
            var character=Character(player);var account=Alliances.Player(character)?.Account??0;if(account<=0)continue;
            var loot=_rewards[group].Where(l=>l.Type!=2 || Rewards.ItemsEnabled).Where(Rewards.Admitted).ToArray();
            try
            {
                if(Mail is { } mail)
                {
                    var (type,param)=RewardMail[group];
                    // The whole original group (items included): the mail claim books items through the inventory continuation.
                    mail.SendSystemMailByTypeParam(character,type,param,_rewards[group].Select(l=>new LocalMailLoot(l.Type,l.SubType,l.Value)).ToArray(),MailKey(key,group));
                }
                else Rewards.Grant(account,character,Source,MailKey(key,group),loot,meta:new{alliance,group});
            }
            catch(Exception error) when(error is InvalidDataException or UnauthorizedAccessException or NpgsqlException){}
        }
    }
    public LocalArkMatch? MatchOf(long alliance,long cycle,int idx=1)
    {
        using var db=_data.OpenConnection();
        return Matches(db,null,"cycle=$1 AND ((blue_alliance=$2 AND blue_idx=$3) OR (red_alliance=$2 AND red_idx=$3))",cycle,alliance,idx).FirstOrDefault();
    }
    public LocalArkMatch[] History(long alliance)
    {
        using var db=_data.OpenConnection();
        return Matches(db,null,"resolved AND (blue_alliance=$1 OR red_alliance=$1) ORDER BY result_ms DESC LIMIT 20",alliance);
    }
    private static LocalArkMatch[] Matches(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"SELECT cycle,slot,blue_alliance,red_alliance,blue_power,red_power,blue_score,red_score,resolved,result_ms,blue_idx,red_idx FROM local_ark_v1_matches WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalArkMatch>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5),r.GetInt32(6),r.GetInt32(7),r.GetBoolean(8),r.GetInt64(9),
            r.GetInt32(10),r.GetInt32(11)));
        return list.ToArray();
    }

    private static void Lock(NpgsqlConnection db,NpgsqlTransaction tx,long alliance)=>Exec(db,tx,"SELECT pg_advisory_xact_lock(726519152,$1)",(int)(alliance%int.MaxValue));
    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);var v=c.ExecuteScalar();return v is DBNull?null:v;}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
}

public sealed class LocalArkWire(VersionedProtocolAdapter protocol,LocalArkStore store)
{
    public const int AsBattleInfoReq=3100,AsBattleEnrollReq=3102,AsBattleUpdateMembersReq=3103,AsBattleHistoryReq=3104,
        AsBattleAsMemberInfoListReq=3120,AsBattleDeleteSubReq=3410,AsBattleCreateSubReq=3401,AsBattleLimitInfoReq=3408;
    public static readonly string[] ApiNames=["ApiAsBattleInfoReq","ApiAsBattleEnrollReq","ApiAsBattleUpdateMembersReq","ApiAsBattleHistoryReq",
        "ApiAsBattleAsMemberInfoListReq","ApiAsBattleDeleteSubReq","ApiAsBattleCreateSubReq","ApiAsBattleLimitInfoReq"];
    public const int PlayerEgyptStatInfoReq=7523,AsBattleHonorInfoReq=3406,RankRangeReq=220;
    public static bool Handles(int api)=>api is AsBattleInfoReq or AsBattleEnrollReq or AsBattleUpdateMembersReq or AsBattleHistoryReq
        or AsBattleAsMemberInfoListReq or AsBattleDeleteSubReq or AsBattleCreateSubReq or AsBattleLimitInfoReq or PlayerEgyptStatInfoReq or AsBattleHonorInfoReq;
    // 220 RankRangeReq is shared (kingdom and event leaderboards): only the Ark season pages ("<Player|As>:EgyptRankSeason:...") here.
    public static bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>Handles(frame.ApiId) ||
        frame.ApiId==RankRangeReq && frame.Fields?.GetValueOrDefault("RankName") is string name && name.Contains(":EgyptRankSeason",StringComparison.Ordinal);
    public LocalArkStore Store=>store;
    public LocalArkBattlefield? Battlefield {get;set;} // local-ark-battlefield-v1
    private byte[] Comm(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static long[] Longs(object? v)=>(v as IEnumerable<object?>)?.Select(x=>x switch{long l=>l,int i=>(long)i,_=>0L}).Where(x=>x>0).ToArray()??[];

    // Campaign menu entry 6 (GVGApply), City Hall >= minHall (registered once in Program.cs through LocalBattleMenu).
    public static Func<long,int,Dictionary<string,object?>?> MenuEntry(LocalArkSettings settings)=>(character,hall)=>new()
        {["Id"]=6,["Unlock"]=hall>=settings.MinHall?3:2,["Reason"]=1,["Order"]=4};

    // The wire team index is 0-based: UIObjectGVGMemberManage sends teamIdx = position-1 (3103), UIObjectGVGTimeSelection
    // curTeamIdx-1 (3102), AsBattleFieldHandler.AsBattleDeleteSubTeamReq idx-1 (3410); absent = 0 (proto2 default). The store
    // numbers teams 1..3 (team I = 1).
    public static int TeamIdx(object? wire)=>(wire switch{int i=>i,long l=>(int)l,_=>0})+1;

    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame request,long character,Action<string>? log=null)
    {
        var f=request.Fields??new Dictionary<string,object?>();
        store.Advance(store.NowMs);
        switch(request.ApiId)
        {
            case AsBattleInfoReq:
            {
                var info=Info(character);
                var teams=(object[])info["EnrollInfo"]!;
                log?.Invoke($"Ark 3101: status {info["Status"]}, teams {teams.Length}, fighters {(teams.Length==0?0:((object[])((Dictionary<string,object?>)teams[0])["Members"]!).Length)}, rooms {((object[])info["Room"]!).Length}");
                return protocol.Frame("ApiAsBattleInfoAck",info);
            }
            case AsBattleUpdateMembersReq:
            {
                var teams=(f.GetValueOrDefault("AllMembers") as IEnumerable<object?>)?.OfType<IReadOnlyDictionary<string,object?>>().ToArray()??[];
                if(teams.Length==0)return Comm(request.ApiId,3114);
                var code=LocalInstanceMaps.CodeOk;
                foreach(var t in teams)
                {
                    var teamIdx=TeamIdx(t.GetValueOrDefault("Idx"));
                    var (ms,rs,cs)=(Longs(t.GetValueOrDefault("Members")),Longs(t.GetValueOrDefault("Reserves")),Longs(t.GetValueOrDefault("Commander")));
                    code=store.SaveMembers(character,teamIdx,ms,rs,cs);
                    log?.Invoke($"Ark 3103: wire Idx {t.GetValueOrDefault("Idx")??"-"} -> team {teamIdx}, members {ms.Length}, reserves {rs.Length}, commanders {cs.Length}, code {code}");
                    if(code!=LocalInstanceMaps.CodeOk)break;
                }
                return Comm(request.ApiId,code);
            }
            case AsBattleEnrollReq:
            {
                var enrolCode=store.Enroll(character,TeamIdx(f.GetValueOrDefault("Idx")),f.GetValueOrDefault("Slot") is int slot?slot:0);
                log?.Invoke($"Ark 3102: wire Idx {f.GetValueOrDefault("Idx")??"-"}, slot {f.GetValueOrDefault("Slot")??"-"}, code {enrolCode}");
                return Comm(request.ApiId,enrolCode);
            }
            case AsBattleDeleteSubReq:
            {
                var deleteCode=store.DeleteTeam(character,TeamIdx(f.GetValueOrDefault("Idx")));
                log?.Invoke($"Ark 3410: wire Idx {f.GetValueOrDefault("Idx")??"-"}, code {deleteCode}");
                // The client has no callback for 3410: the changed team list comes with 3115 AsBattleInfoNtf (DealBattleInfo).
                return Comm(request.ApiId,deleteCode).Concat(InfoNtf(character)).ToArray();
            }
            case AsBattleCreateSubReq:
            {
                // local-ark-teams-v1: 3401 (no fields) -> the next team as an empty entry. UIObjectGVGCreateTeamPopUp.SelectTeam opens
                // GVGMemberManage for the new index on the OK, built from AsBattleFieldData.EnrollInfo: 3115 first, then the CommAck.
                var createCode=store.CreateSub(character,out var created);
                log?.Invoke($"Ark 3401: team {(created>0?created:"-")} created, code {createCode}");
                var ntf=InfoNtf(character);
                return ntf.Concat(Comm(request.ApiId,createCode)).ToArray();
            }
            case PlayerEgyptStatInfoReq:
            {
                // GVGApply BtnPersonalData -> GVGEgyptPersonalDataPopUp: 7523 -> 7524 from the personal battle records (local-ark-records-v1).
                var player=f.GetValueOrDefault("PlayerId") is long pid && pid>0?pid:LocalInstanceMaps.PlayerId(character);
                var stats=Stats(LocalArkStore.Character(player));
                stats["PlayerId"]=player;
                if(f.GetValueOrDefault("Mode") is { } mode)stats["Mode"]=mode;
                log?.Invoke($"Ark 7524: player {player}, matches {stats["MatchCnt"]}, wins {stats["MatchWinCnt"]}, MVP {stats["MvpCnt"]}");
                return protocol.Frame("ApiPlayerEgyptStatInfoAck",stats);
            }
            case AsBattleHonorInfoReq:
                // 3406 -> 3407: Osiris League honor (league seasons are not part of this server; own rule: 0, no entries).
                return protocol.Frame("ApiAsBattleHonorInfoAck",new Dictionary<string,object?>{["Code"]=LocalInstanceMaps.CodeOk,["HonorScore"]=0,["Infos"]=Array.Empty<object>()});
            case RankRangeReq:
                // GVGAllDatasPopUp: Osiris League (Champions) season rankings. No league seasons on this server (own rule): empty list.
                log?.Invoke($"Ark 221: league season ranking {f.GetValueOrDefault("RankName")} -> empty");
                return protocol.Frame("ApiRankListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()});
            case AsBattleLimitInfoReq:
            {
                // 3408 -> 3409 {LimitInfos (player -> ABLimitReason), AllMembers}: no limits (own rule), every alliance member.
                var me=store.Alliances.Member(character);
                return protocol.Frame("ApiAsBattleLimitInfoAck",new Dictionary<string,object?>{["Code"]=LocalInstanceMaps.CodeOk,["LimitInfos"]=Array.Empty<object>(),
                    ["AllMembers"]=me is null?Array.Empty<object>():store.Alliances.Members(me.Alliance).Select(m=>(object)LocalInstanceMaps.PlayerId(m.Character)).ToArray()});
            }
            case AsBattleHistoryReq:
            {
                var alliance=store.Alliances.Member(character)?.Alliance??0;
                return protocol.Frame("ApiAsBattleHistoryAck",new Dictionary<string,object?>{["List"]=alliance==0?Array.Empty<object>():store.History(alliance).Select(m=>(object)Result(m,alliance)).ToArray()});
            }
            case AsBattleAsMemberInfoListReq:
            {
                var me=store.Alliances.Member(character);
                var members=me is null?[]:store.Alliances.Members(me.Alliance);
                var abbr=me is null?"":store.Alliances.Alliance(me.Alliance)?.Abbr??"";
                return protocol.Frame("ApiAsBattleAsMemberInfoListAck",new Dictionary<string,object?>
                {
                    ["code"]=LocalInstanceMaps.CodeOk,["AllianceId"]=me?.Alliance??0L,["Full"]=true,
                    ["Members"]=members.Select(m=>
                    {
                        var p=store.Alliances.Player(m.Character);
                        return (object)new Dictionary<string,object?>
                        {
                            ["PlayerId"]=LocalInstanceMaps.PlayerId(m.Character),["HeroInfos"]=Array.Empty<object>(),["Power"]=p?.Power??0L,
                            ["TroopPower"]=p?.Power??0L,["MatchPower"]=p?.Power??0L,["MaxTire"]=1,["Name"]=p?.Name??"",["Avatr"]="1",
                            ["Grade"]=m.Grade,["Title"]=m.Title,["Comfirm"]=true,["KillScore"]=0L,["ServerId"]=p?.Kingdom??1,["Abbr"]=abbr
                        };
                    }).ToArray(),
                    ["DisablePlyIds"]=Array.Empty<object>()
                });
            }
        }
        throw new InvalidOperationException("Not an Ark of Osiris request");
    }

    public Dictionary<string,object?> Info(long character)
    {
        var now=store.NowMs;var s=store.Schedule(now);var status=s.Status(now);
        var me=store.Alliances.Member(character);
        var counts=store.SlotCounts(s.CycleStart);var total=counts.Values.Sum();
        var f=new Dictionary<string,object?>
        {
            ["Code"]=LocalInstanceMaps.CodeOk,["StartTime"]=s.CycleStart,["EndTime"]=s.CycleEnd,["Status"]=status,
            ["EnrollStTm"]=s.CycleStart,["EnrollEndTm"]=s.EnrollEnd,["WarStTm"]=s.WarStart,["WarEndTm"]=s.WarEnd,
            ["EnableMapSkill"]=false,["MapId"]=Battlefield?.Rules.MapId??1,["GradeId"]=0,["BGradeMinLimitMembers"]=LocalArkStore.MinTeam,["AGradeASLimit"]=20,
            ["EnrollLimitNum"]=200,["TotalEnrollNum"]=total,
            ["BattleCfg"]=s.SlotStarts.Select((t,i)=>(object)new Dictionary<string,object?>{["BattleId"]=i+1,["StartTime"]=t,
                ["EnrollNum"]=(float)Math.Min(1.0,counts.GetValueOrDefault(i+1)/10.0),["EnrollAsNum"]=counts.GetValueOrDefault(i+1),["Recommend"]=0}).ToArray(),
            ["EvtBattleCfg"]=Array.Empty<object>(),["EnrollInfo"]=Array.Empty<object>(),["Room"]=Array.Empty<object>()
        };
        if(me is null)return f;
        // local-ark-teams-v1: EnrollInfo[i] and Room[i] are team i+1 (AsBattleFieldHandler; 0-based on the wire).
        var teams=store.Teams(me.Alliance,s.CycleStart).OrderBy(t=>t.Idx).ToArray();
        if(teams.Length==0)
        {
            // UIObjectGVGCreateTeamPopUp.InitUI/SelectTeam only offers "manage/register" for an existing EnrollInfo entry (or the
            // next index after existing ones); with no entry at all the officer gets two unlabeled buttons and "contact the
            // leader" (client test inst-005). Own rule: during enrolment the alliance always has team I as an empty entry
            // (Slot 0), which the officer fills through "manage" (3120/3103) and registers (3102).
            if(status==0)f["EnrollInfo"]=new object[]{EmptyTeam()};
            return f;
        }
        f["EnrollInfo"]=teams.Select(team=>(object)new Dictionary<string,object?>
        {
            ["Slot"]=team.Slot,["Members"]=team.Members.Cast<object>().ToArray(),["LockedMembers"]=Array.Empty<object>(),["State"]=team.State,
            ["LimitMembers"]=Array.Empty<object>(),["Reserves"]=team.Reserves.Cast<object>().ToArray(),["MatchPower"]=team.Power,
            ["Officers"]=team.Commanders.Cast<object>().ToArray(),["CreatePlyId"]=LocalInstanceMaps.PlayerId(team.CreatedBy),["Power"]=team.Power,
            ["LastEnrollIds"]=Array.Empty<object>(),["MemWorks"]=Array.Empty<object>()
        }).ToArray();
        // Rooms in team order up to the first team without a pairing (Room[i] must stay team i).
        var rooms=new List<object>();
        if(status>=1)
            foreach(var team in teams)
            {
                if(team.Slot<=0 || store.MatchOf(me.Alliance,s.CycleStart,team.Idx) is not { } m)break;
                rooms.Add(Room(m,s,now,character));
            }
        f["Room"]=rooms.ToArray();
        return f;
    }

    // 7524 PlayerEgyptStatInfoAck from the records (own rule): matches, wins, current/longest win streak, MVP count, Ark deliveries
    // (FlagCnt), averages of personal score, kills (KillScore and Kill) and returned wounded (AvgHealCnt); league counters 0.
    public Dictionary<string,object?> Stats(long character)
    {
        var records=store.Records(character);
        int Avg(Func<LocalArkStore.Record,double> f)=>records.Length==0?0:(int)Math.Round(records.Average(f));
        int streak=0,best=0;
        foreach(var r in records){streak=r.Won?streak+1:0;best=Math.Max(best,streak);}
        return new()
        {
            ["PlayerId"]=LocalInstanceMaps.PlayerId(character),["AvgKillScore"]=Avg(r=>r.Kills),["AvgKill"]=Avg(r=>r.Kills),["WildBattleLossRatio"]=0f,
            ["RallyBattleCnt"]=0,["GarrisonBattleCnt"]=0,["RallyLossRatio"]=0f,["GarrisonLossRatio"]=0f,["AvgScore"]=Avg(r=>r.Score),["AvgGatherCnt"]=0,
            ["AvgHealCnt"]=Avg(r=>r.Healing),["SkillCastCnt"]=0,["LeagueJoinCnt"]=0,["LeagueWinCnt"]=0,["EgyptHonor"]=Array.Empty<object>(),
            ["MatchCnt"]=records.Length,["MatchWinCnt"]=records.Count(r=>r.Won),["CurWinStreak"]=streak,["MaxWinStreak"]=best,
            ["FlagCnt"]=records.Count(r=>r.Flag>0),["MvpCnt"]=records.Count(r=>r.Mvp),["RGLossRatio"]=0f,["HeroCnt"]=0
        };
    }
    // 3115 AsBattleInfoNtf = 3101 without EvtBattleCfg/ReadyCheckId (DealBattleInfo, EVENT_AS_BATTLE_INFO_CHANGED).
    private byte[] InfoNtf(long character){var info=Info(character);info.Remove("EvtBattleCfg");info.Remove("ReadyCheckId");return protocol.Frame("ApiAsBattleInfoNtf",info);}

    private static Dictionary<string,object?> EmptyTeam()=>new()
    {
        ["Slot"]=0,["Members"]=Array.Empty<object>(),["LockedMembers"]=Array.Empty<object>(),["State"]=0,["LimitMembers"]=Array.Empty<object>(),
        ["Reserves"]=Array.Empty<object>(),["MatchPower"]=0L,["Officers"]=Array.Empty<object>(),["CreatePlyId"]=0L,["Power"]=0L,
        ["LastEnrollIds"]=Array.Empty<object>(),["MemWorks"]=Array.Empty<object>()
    };

    private Dictionary<string,object?> Base(long alliance,bool blue,long power,int score,int idx=1,long cycle=0)
    {
        if(alliance<0)return new(){["IsBlue"]=blue,["AllianceId"]=alliance,["Abbr"]="OSR",["Name"]="Osiris Guardians",["Members"]=LocalArkStore.MaxPlayers,
            ["MemberMax"]=LocalArkStore.MaxPlayers,["ServerId"]=1,["Power"]=power,["Score"]=score,["Logo"]="1",["Leader"]="",["Idx"]=0,["MatchPower"]=power};
        var a=store.Alliances.Alliance(alliance);
        var team=store.Teams(alliance,cycle>0?cycle:store.Schedule(store.NowMs).CycleStart).FirstOrDefault(t=>t.Idx==idx);
        return new()
        {
            ["IsBlue"]=blue,["AllianceId"]=alliance,["Abbr"]=a?.Abbr??"",["Name"]=a?.Name??"",["Members"]=team?.Fighters??0,
            ["MemberMax"]=LocalArkStore.MaxPlayers,["ServerId"]=a?.Kingdom??1,["Power"]=power,["Score"]=score,["Logo"]=a?.Logo??"1",
            ["Leader"]=a is null?"":store.Alliances.Player(a.Owner)?.Name??"",["Idx"]=idx-1,["MatchPower"]=power
        };
    }
    private Dictionary<string,object?> Room(LocalArkMatch m,LocalArkSchedule s,long now,long character)
    {
        var start=s.SlotStarts[m.Slot-1];var end=s.SlotEnd(m.Slot);
        var state=m.Resolved?3:now>=start?2:1; // AsBattleRoomState Matched 1, Running 2, End 3
        // local-ark-battlefield-v2: live points of the running battlefield on the battle page.
        var live=state==2?Battlefield?.LiveScore(m,now):null;
        var room=new Dictionary<string,object?>
        {
            ["AsInfos"]=new object[]{Base(m.Blue,true,m.BluePower,live?.Blue??m.BlueScore,m.BlueIdx,m.Cycle),Base(m.Red,false,m.RedPower,live?.Red??m.RedScore,m.RedIdx,m.Cycle)},
            ["State"]=state,["StartTime"]=start,["EndTime"]=end,["Slot"]=m.Slot,["RoomId"]=m.Slot,["Stage"]=0
        };
        Battlefield?.Sweep(now);
        if(m.Resolved)room["Result"]=Result(m,0);
        else if(state==2 && Battlefield?.DungeonFor(m,start,end,character,now) is { } dungeon)room["Dungeon"]=dungeon;
        return room;
    }
    private Dictionary<string,object?> Result(LocalArkMatch m,long viewer)
    {
        var blue=Base(m.Blue,true,m.BluePower,m.BlueScore,m.BlueIdx,m.Cycle);var red=Base(m.Red,false,m.RedPower,m.RedScore,m.RedIdx,m.Cycle);
        return new()
        {
            ["Time"]=m.ResultMs,["V1Id"]=m.Blue,["V2Id"]=m.Red,["V1Score"]=m.BlueScore,["V2Score"]=m.RedScore,
            ["V1Name"]=blue["Name"],["V2Name"]=red["Name"],["V1Abbr"]=blue["Abbr"],["V2Abbr"]=red["Abbr"],
            ["V1MemCnt"]=blue["Members"],["V2MemCnt"]=red["Members"],["V1MemMax"]=LocalArkStore.MaxPlayers,["V2MemMax"]=LocalArkStore.MaxPlayers,
            ["V1Logo"]=blue["Logo"],["V2Logo"]=red["Logo"],["V1Power"]=m.BluePower,["V2Power"]=m.RedPower,["V1Idx"]=m.BlueIdx-1,["V2Idx"]=m.Red<0?0:m.RedIdx-1,
            ["PlySide"]=viewer==m.Red?2L:1L
        };
    }
}
