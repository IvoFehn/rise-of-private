using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Npgsql;

// Own rules local-ceroli-v1 / local-ceroli-v2 (docs/local-rules/ceroli.md): Ceroli Crisis (TeamDungeon / Td*) on the shared instance
// maps (local-instances-v1). Original client 1.1.12.20 contract (TeamDungeonHandler / TeamDungeonMgr / UIObjectTeamDungeon*):
//  entry   : 1201 EventListNtf event UIType "TeamDungeon" (UIObjectAllUIEventMainPage_TeamDungeon, Go -> TeamDungeonMainPage);
//            the campaign menu (GVGEntranceData.BattleMenuTable) has no TeamDungeon id.
//  lobby   : 3837 TdGetInfoReq -> 3844 {Code OK, Open, UseEvent, Stages[{CfgId,State 2|3,BossRewardCnt[3],RefreshTime s,Open}]};
//            3818 -> 3819 {Code, Info?}; 3820 TdTeamCreateReq{TargetId,MemberCnt} -> 3821 {Info}; 3828 TdMatchStartReq{TargetId,Random,
//            MemberCnt} -> 3829 {Team}; 3832 TdMatchInfoUpdateNtf {Info{State,Choices}} (TdStop drops the client team, Matching 1,
//            WaitReady 2 -> Ready 3); 3831 TdMatchChoiceReq{Confirm} -> CommAck; 3804 TdUpdateNtf {Code, Stages, Dungeon{State Running 3,
//            Type 4}} only acts after Ready (HandleTdUpdateEx). Team changes: 3827 TdTeamInfoUpdateNtf {Type, Info, KickIds}
//            (HandleTdTeamInfoUpdateNtf: Disband/own id in KickIds clears the team, otherwise BuildTeamInfo(Info)).
//            Invite (TeamManage BtnInvite): ShareHelper.TeamInvide -> chat share card TEAM_INVITE {TeamId}, then 3835 -> 3836 {Info};
//            the card (MiniChat proto 15) and TeamDungeonHandler.JoinTeamReq send 3822 {TeamId} -> CommAck (callback opens TeamManage).
//            Random (MainPage Page2_BtnRandom): 3828 with Random=true and no team. 8430 TdMatchStopReq.
//  enter   : plain 3010 LandDungeonMapReq{Session} -> 3011; wrapped 3008 -> 3009 {WorldMap with Castle}; wrapped 3801 ->
//            3802 {Width,Height,...} (Width/Height required); wrapped 1159 -> 1160, 1004 -> CommAck.
//  battle  : wrapped 3803 TdBattleUpdateNtf {State Ready 1/Fight 2/Success 3/Fail 4, Members, Bosses, MemberRewards (opens
//            TeamDungeon_Victory), DestroyTime s}; the HUD drops battle updates of another session.
//  in run  : 1007 MoveReq / 1012 DispatchTroopReq / 1009 / 1014 / 3845 TroopStationReq (HUD "station and recover"), 1010/1050 paths,
//            3856 TdUseSkillReq{SkillId,Target,Pos} -> CommAck (callback checks Code) with skills from 3855 TdBattleSkillsNtf
//            {Skills[{SkillId = DungeonSkill_DungeonSkill.Id, Type, Slot, Cd abs s}], Energy, PublicCd abs s, Job}; 3843
//            DropRollChoiceReq{DropId,Confirm} -> CommAck with 3842 DropRollUpdateNtf {Elements} (TeamDungeonHUD_RollBar, times in s);
//            3846 TdVisitWidgetReq -> 3847.
//  exit    : plain 3014 ExitDungeonMapReq{Session} -> CommAck (TeamDungeonMgr.EndTeamDungeon) -> city.
//  legend  : stage 31 (difficulty 6, HeroModeEnable) shows only when HeroHandler.HeroKvkState >= 2 and the TeamDungeon event carries
//            a non-empty HeroModeSkill (TeamDungeonHandler.IsOpenLegendDifficulty, proto 119).
// Own rules: see ceroli.md (v1: solo, server-resolved; v2: teams up to MaxMemberCnt, simple combat, skills, drop rolls, stage 31).
public sealed record LocalCeroliTeamSettings(int RandomWaitSeconds,int ReadySeconds);
public sealed record LocalCeroliCombatSettings(long BossHp,long TroopDps,long SkillDamage,double MarchSpeed,int RollSeconds,int[] DpsSkills,
    int EnergyStart,bool TimeoutSuccess);
public sealed record LocalCeroliLegendSettings(int Stage,(int SkillId,int Level)[] HeroModeSkills,double BossHpFactor);
public sealed record LocalCeroliSettings(string Revision,int[] Stages,int ResultDelaySeconds,int DestroySeconds,int WidthTiles,int HeightTiles,
    double BornX,double BornY,(double X,double Y)[] Bosses)
{
    // v2 (optional blocks; absent = v1 behaviour): team rules, combat, legendary stage.
    public LocalCeroliTeamSettings Team {get;init;}=new(0,0);
    public LocalCeroliCombatSettings? Combat {get;init;}
    public LocalCeroliLegendSettings? Legend {get;init;}
    // fogOpen (v2): answer the in-map 1041 ApiFogReq with a fully open fog raster (ApiFogInfoNewNtf) instead of a bare CommAck.
    public bool FogOpen {get;init;}
    // Y offset of every map position on the wire (default 0). inst200-008 tried 21600 (kingdom row 3): the client already adds the
    // row itself (camera clamped at 28770 = 23460 + 21600), so the default stays 0; kept as a test switch.
    public double RowOffsetY {get;init;}
    // Stage theme skills (3844 Stages[].Skills, own rule): TeamDungeonHandler.GetBuffListTheme (proto 61, the buff list of an NPC square
    // when a boss is tapped) reads stageInfos[currentCfgId].skills[1..3].SkillId without a nil check (client test inst200-012 crash at
    // TeamDungeonHandler.lua:1206). Exactly 3 entries; skill_Skill raid skills so HeroHandler.GetSkillConfig finds name and icon.
    public (int SkillId,int Level)[] ThemeSkills {get;init;}=[(55701,1),(55801,1),(55901,1)];
    public static LocalCeroliSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCeroliSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("ceroli",out var c) || !c.GetProperty("enabled").GetBoolean())return null;
        var revision=c.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-ceroli-",StringComparison.Ordinal))throw new InvalidDataException("ceroli.revision must start with local-ceroli-");
        var g=c.GetProperty("geometry");
        var s=new LocalCeroliSettings(revision,c.GetProperty("stages").EnumerateArray().Select(x=>x.GetInt32()).ToArray(),
            c.GetProperty("resultDelaySeconds").GetInt32(),c.GetProperty("destroySeconds").GetInt32(),
            g.GetProperty("widthTiles").GetInt32(),g.GetProperty("heightTiles").GetInt32(),g.GetProperty("bornX").GetDouble(),g.GetProperty("bornY").GetDouble(),
            g.GetProperty("bosses").EnumerateArray().Select(b=>(b[0].GetDouble(),b[1].GetDouble())).ToArray());
        var max=Math.Min(s.WidthTiles,s.HeightTiles)*180.0;
        if(s.Stages.Length==0 || s.ResultDelaySeconds is <3 or >3600 || s.DestroySeconds is <3 or >600 || s.WidthTiles is <4 or >40 || s.HeightTiles is <4 or >40 ||
           s.Bosses.Length!=3 || s.Bosses.Append((s.BornX,s.BornY)).Any(p=>p.Item1<=0 || p.Item2<=0 || p.Item1>=max || p.Item2>=max))
            throw new InvalidDataException("ceroli settings invalid (3 bosses, positions inside widthTiles x heightTiles x 180)");
        static int Opt(JsonElement e,string k,int d)=>e.TryGetProperty(k,out var v)?v.GetInt32():d;
        if(c.TryGetProperty("fogOpen",out var fog))s=s with{FogOpen=fog.GetBoolean()};
        if(g.TryGetProperty("rowOffsetY",out var row))s=s with{RowOffsetY=row.GetDouble()};
        if(s.RowOffsetY is <0 or >100_000)throw new InvalidDataException("ceroli.geometry.rowOffsetY must be 0..100000");
        if(c.TryGetProperty("themeSkills",out var th))s=s with{ThemeSkills=th.EnumerateArray().Select(x=>(x[0].GetInt32(),x[1].GetInt32())).ToArray()};
        if(s.ThemeSkills.Length!=3 || s.ThemeSkills.Any(x=>x.SkillId<=0 || x.Level<=0))
            throw new InvalidDataException("ceroli.themeSkills: exactly 3 [skillId, level] pairs (GetBuffListTheme reads skills[1..3])");
        if(c.TryGetProperty("team",out var t))
        {
            s=s with{Team=new(Opt(t,"randomWaitSeconds",0),Opt(t,"readySeconds",0))};
            if(s.Team.RandomWaitSeconds is <0 or >1800 || s.Team.ReadySeconds is <0 or >600)throw new InvalidDataException("ceroli.team: randomWaitSeconds 0..1800, readySeconds 0..600");
        }
        if(c.TryGetProperty("combat",out var k) && (!k.TryGetProperty("enabled",out var on) || on.GetBoolean()))
        {
            var combat=new LocalCeroliCombatSettings(k.GetProperty("bossHp").GetInt64(),k.GetProperty("troopDps").GetInt64(),k.GetProperty("skillDamage").GetInt64(),
                k.GetProperty("marchSpeed").GetDouble(),Opt(k,"rollSeconds",20),
                k.TryGetProperty("dpsSkills",out var ds)?ds.EnumerateArray().Select(x=>x.GetInt32()).ToArray():[8,13,22],Opt(k,"energyStart",160),
                !k.TryGetProperty("timeoutResult",out var tr) || tr.GetString()!="fail");
            if(combat.BossHp<=0 || combat.TroopDps<0 || combat.SkillDamage<0 || combat.MarchSpeed is <=0 or >5000 || combat.RollSeconds is <5 or >600 ||
               combat.DpsSkills.Length is <1 or >3 || combat.EnergyStart is <0 or >200)
                throw new InvalidDataException("ceroli.combat: bossHp > 0, troopDps/skillDamage >= 0, marchSpeed 0..5000, rollSeconds 5..600, 1..3 dpsSkills, energyStart 0..200");
            s=s with{Combat=combat};
        }
        if(c.TryGetProperty("legend",out var l))
        {
            var legend=new LocalCeroliLegendSettings(Opt(l,"stage",31),l.GetProperty("heroModeSkills").EnumerateArray().Select(x=>(x[0].GetInt32(),x[1].GetInt32())).ToArray(),
                l.TryGetProperty("bossHpFactor",out var f)?f.GetDouble():1);
            if(legend.HeroModeSkills.Length==0 || legend.BossHpFactor is <=0 or >100 || !s.Stages.Contains(legend.Stage))
                throw new InvalidDataException("ceroli.legend: heroModeSkills required, bossHpFactor 0..100, stage listed in ceroli.stages");
            s=s with{Legend=legend};
        }
        return s;
    }
}

public sealed record LocalCeroliBoss(int HeroId,int BarbarianId,int Level,LocalLoot[] Reward)
{
    // Map square commander and units (client test inst200-011: a square hero carrying the hero_Hero ROW id 12445 crashed
    // GuardianFormationMap.SetHeroUnit with a null hero; squares name the HeroID + Star like the kingdom barbarians,
    // LocalCombatRules): barbarian_Barbarian.EnemyTroops -> pve_troops_EnemyTroops Hero1ID (hero_Hero row) / Hero1Level ->
    // pve_troops_Troops TroopType/TroopNum.
    public int SquareHeroId {get;init;}
    public int SquareStar {get;init;}=1;
    public int SquareLevel {get;init;}=1;
    public (int UnitId,long Count)[] SquareUnits {get;init;}=[(4,60_000)];
}
public sealed record LocalCeroliStage(int Id,int Chapter,int Difficulty,int LevelLimit,long PowerLimit,int GameTime,int RefreshSpan,int RefreshCount,
    int MemberCnt,string Map,LocalCeroliBoss[] Bosses)
{
    public bool HeroMode {get;init;}
}
// DungeonSkill_DungeonSkill row (Id = the SkillId the client sends in 3856 and expects in 3850/3855).
public sealed record LocalCeroliSkill(int Id,int Type,int Cd,int NeedEnergy,int TargetType,int PlayerTarget,double Area,int PublicCd);

public sealed class LocalCeroliRules
{
    public LocalCeroliSettings Settings {get;}
    public IReadOnlyDictionary<int,LocalCeroliStage> Stages {get;}
    public IReadOnlyDictionary<int,LocalCeroliSkill> Skills {get;init;}=new Dictionary<int,LocalCeroliSkill>();
    // Dungeon_const Random_Reward_ID (group of the drop rolls), Td_* skill constants.
    public LocalLoot[] RollLoot {get;init;}=[];
    public int EnergyUnit {get;init;}=20;
    public int EnergyMax {get;init;}=200;
    public int EnergyPerSec {get;init;}=2;
    private LocalCeroliRules(LocalCeroliSettings s,Dictionary<int,LocalCeroliStage> stages){Settings=s;Stages=stages;}
    public static LocalCeroliRules FromTables(Func<string,Dictionary<string,JsonElement>[]> table,LocalCeroliSettings settings)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static long L(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(long)v.GetDouble():0;
        static double F(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var rewards=table("rewards_Rewards").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,
            g=>g.OrderBy(r=>I(r,"DefaultSortIndex")).Select(r=>new LocalLoot(I(r,"Type"),I(r,"SubType"),L(r,"Value"))).ToArray());
        var bars=table("Dungeon_DungeonBar").GroupBy(r=>I(r,"BossHeroID")).ToDictionary(g=>g.Key,g=>g.OrderBy(r=>I(r,"LEVEL")).First());
        var barbarianRows=table("barbarian_Barbarian").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
        var barbarians=barbarianRows.Keys.ToHashSet();
        var skillRows=table("skill_Skill").Select(r=>(I(r,"Id"),I(r,"Level"))).ToHashSet();
        if(settings.ThemeSkills.FirstOrDefault(x=>!skillRows.Contains(x)) is var miss && miss!=default)
            throw new InvalidDataException("ceroli.themeSkills "+miss.SkillId+":"+miss.Level+" missing in skill_Skill (HeroHandler.GetSkillConfig)");
        var heroRows=table("hero_Hero").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>(HeroId:I(g.First(),"HeroID"),Star:Math.Max(1,I(g.First(),"Star"))));
        var enemy=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var troopRows=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        LocalCeroliBoss Square(LocalCeroliBoss boss)
        {
            var e=barbarianRows.TryGetValue(boss.BarbarianId,out var bar) && enemy.TryGetValue(I(bar,"EnemyTroops"),out var en)?en:null;
            var leader=e is not null && heroRows.TryGetValue(I(e,"Hero1ID"),out var l)?l:heroRows.TryGetValue(boss.HeroId,out var own)?own:(HeroId:0,Star:1);
            if(leader.HeroId<=0)throw new InvalidDataException("Ceroli boss "+boss.HeroId+" without a hero_Hero commander");
            var units=e is not null && troopRows.TryGetValue(I(e,"Troops"),out var rows)
                ?rows.Select(t=>(UnitId:I(t,"TroopType"),Count:(long)L(t,"TroopNum"))).Where(u=>u.UnitId>0 && u.Count>0).ToArray():[];
            return boss with{SquareHeroId=leader.HeroId,SquareStar=leader.Star,SquareLevel=Math.Max(1,e is null?boss.Level:I(e,"Hero1Level")),
                SquareUnits=units.Length>0?units:[(4,60_000)]};
        }
        var stages=new Dictionary<int,LocalCeroliStage>();
        foreach(var r in table("Dungeon_DungeonMap"))
        {
            var id=I(r,"ID");
            if(!settings.Stages.Contains(id))continue;
            if(I(r,"Open")!=1 || S(r,"Map")!="Dungeon_1")throw new InvalidDataException("Ceroli stage "+id+" is not an open Dungeon_1 row");
            var bosses=Enumerable.Range(1,I(r,"BossNum")).Select(n=>I(r,"BossHero"+n.ToString(CultureInfo.InvariantCulture)+"_ID")).Select(h=>
            {
                if(!bars.TryGetValue(h,out var b) || !barbarians.Contains(I(b,"BarbarianID")))throw new InvalidDataException("Ceroli boss "+h+" without Dungeon_DungeonBar/barbarian row");
                return Square(new LocalCeroliBoss(h,I(b,"BarbarianID"),Math.Max(1,I(b,"LEVEL")),rewards.GetValueOrDefault(I(b,"Reward"))??[]));
            }).ToArray();
            if(bosses.Length!=3)throw new InvalidDataException("Ceroli stage "+id+" needs 3 bosses (TeamDungeonMainPage counts #BossRewardCnt)");
            stages[id]=new(id,I(r,"Chapter"),I(r,"Difficulty"),I(r,"LevelLimit"),L(r,"PowerLimit"),I(r,"GameTime"),Math.Max(3600,I(r,"RefreshSpan")),
                Math.Max(1,I(r,"RefreshCount")),Math.Max(1,I(r,"MemberCnt")),S(r,"Map"),bosses){HeroMode=I(r,"HeroModeEnable")==1};
        }
        if(stages.Count!=settings.Stages.Distinct().Count())throw new InvalidDataException("ceroli.stages must be Dungeon_DungeonMap rows");
        if(settings.Combat is null)return new(settings,stages);
        var consts=table("Dungeon_const").ToDictionary(r=>S(r,"Key"),r=>I(r,"Value"));
        var skillConsts=table("DungeonSkill_Const").ToDictionary(r=>S(r,"Key"),r=>I(r,"Value"));
        var skills=table("DungeonSkill_DungeonSkill").Where(r=>I(r,"Active")==1).ToDictionary(r=>I(r,"Id"),
            r=>new LocalCeroliSkill(I(r,"Id"),I(r,"Type"),I(r,"Cd"),I(r,"NeedEnergy"),I(r,"TargetType"),I(r,"PlayerTarget"),F(r,"Area"),Math.Max(0,I(r,"PublicCd"))));
        foreach(var id in settings.Combat.DpsSkills)
            if(!skills.TryGetValue(id,out var k) || k.Type is not (21 or 22 or 99))throw new InvalidDataException("ceroli.combat.dpsSkills: active DPS/common DungeonSkill_DungeonSkill ids required");
        return new(settings,stages)
        {
            Skills=skills,RollLoot=rewards.GetValueOrDefault(consts.GetValueOrDefault("Random_Reward_ID"))??[],
            EnergyUnit=Math.Max(1,skillConsts.GetValueOrDefault("Td_Energy_Unit",20)),EnergyMax=Math.Max(1,skillConsts.GetValueOrDefault("Td_Max_Energy",200)),
            EnergyPerSec=Math.Max(0,skillConsts.GetValueOrDefault("Td_Energy_PerSec",2))
        };
    }
}

public sealed record LocalCeroliStageState(int CfgId,bool Finished,int Rewarded,long PeriodEndMs);

public static class LocalCeroliService{public static LocalCeroliStore? Current{get;set;}}

public sealed class LocalCeroliStore : IDisposable
{
    public const string Source="local-ceroli";
    private readonly NpgsqlDataSource _data;
    private readonly TimeProvider _clock;
    public LocalCeroliRules Rules {get;}
    public LocalMailStore? Mail {get;set;}
    // Player name, alliance abbreviation, power (set by the host from the alliance store; neutral without).
    public Func<long,(string Name,string Abbr,long Power)>? Player {get;set;}
    public long NowMs=>_clock.GetUtcNow().ToUnixTimeMilliseconds();
    public LocalCeroliStore(string connection,LocalCeroliRules rules,TimeProvider? clock=null)
    {_data=NpgsqlDataSource.Create(connection);Rules=rules;_clock=clock??TimeProvider.System;}
    public void Dispose()=>_data.Dispose();
    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726519160)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_ceroli_v1_progress(
             character_id bigint NOT NULL,cfg_id integer NOT NULL,finished boolean NOT NULL DEFAULT false,
             period_start bigint NOT NULL DEFAULT 0,rewarded integer NOT NULL DEFAULT 0,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,cfg_id));
            """);
        tx.Commit();
    }
    public long PeriodStart(LocalCeroliStage s,long now)=>now/(s.RefreshSpan*1000L)*(s.RefreshSpan*1000L);
    public LocalCeroliStageState[] States(long character)
    {
        var now=NowMs;var rows=new Dictionary<int,(bool,long,int)>();
        using(var db=_data.OpenConnection())
        using(var c=Cmd(db,null,"SELECT cfg_id,finished,period_start,rewarded FROM local_ceroli_v1_progress WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())while(r.Read())rows[r.GetInt32(0)]=(r.GetBoolean(1),r.GetInt64(2),r.GetInt32(3));
        return Rules.Settings.Stages.Select(id=>
        {
            var s=Rules.Stages[id];var period=PeriodStart(s,now);
            var (fin,start,rew)=rows.GetValueOrDefault(id);
            return new LocalCeroliStageState(id,fin,start==period?rew:0,period+s.RefreshSpan*1000L);
        }).ToArray();
    }
    // A won run: marks the stage finished; true when the run is still within the rewarded runs of this period.
    public bool RecordWin(long character,int cfg)
    {
        var s=Rules.Stages[cfg];var now=NowMs;var period=PeriodStart(s,now);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"INSERT INTO local_ceroli_v1_progress(character_id,cfg_id,updated_ms) VALUES($1,$2,$3) ON CONFLICT DO NOTHING",character,cfg,now);
        Exec(db,tx,"UPDATE local_ceroli_v1_progress SET rewarded=0,period_start=$3 WHERE character_id=$1 AND cfg_id=$2 AND period_start<>$3",character,cfg,period);
        var rewarded=Exec(db,tx,"UPDATE local_ceroli_v1_progress SET finished=true,rewarded=rewarded+1,updated_ms=$4 WHERE character_id=$1 AND cfg_id=$2 AND rewarded<$3",
            character,cfg,s.RefreshCount,now)==1;
        if(!rewarded)Exec(db,tx,"UPDATE local_ceroli_v1_progress SET finished=true,updated_ms=$3 WHERE character_id=$1 AND cfg_id=$2",character,cfg,now);
        tx.Commit();return rewarded;
    }
    public LocalLoot[] RunLoot(int cfg)=>Rules.Stages[cfg].Bosses.SelectMany(b=>b.Reward).GroupBy(l=>(l.Type,l.SubType))
        .Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value))).ToArray();
    // Reward mail (TdKillNpc, KillTeamdungeonNpcMail lists the attachment); dedupe per run session (and member).
    public long SendRewardMail(long character,string session,LocalLoot[] loot)=>SendMail(character,"ceroli:"+session,loot);
    public long SendMail(long character,string dedupe,LocalLoot[] loot)=>Mail is { } mail && loot.Length>0
        ?mail.SendReport(character,"TdKillNpc",[],"",loot.Select(l=>new LocalMailLoot(l.Type,l.SubType,l.Value)).ToArray(),dedupe,"SystemBox"):0;

    private static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args){using var c=Cmd(db,tx,sql,args);return c.ExecuteNonQuery();}
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var v in args)c.Parameters.AddWithValue(v);return c;}
}

// ---------------------------------------------------------------- teams (shared by all connections)
public sealed class LocalCeroliTeam
{
    public long Id;public int Cfg;public long Leader;public bool Random;public int Match;public string? Session;public long InviteTimeSec;
    public long MatchStartMs;public int Version;
    public readonly List<long> Members=[];
    public readonly Dictionary<long,bool> Choices=[];
}
public sealed class LocalCeroliTeams
{
    public static LocalCeroliTeams Shared {get;}=new();
    public readonly object Gate=new();
    private readonly Dictionary<long,LocalCeroliTeam> _byId=[];
    private readonly Dictionary<long,LocalCeroliTeam> _byMember=[];
    private long _next;
    // Lobby loadout per character (3853 TdUpdateSkillReq; own rule: memory only, default job DPS).
    public readonly ConcurrentDictionary<long,(int Job,int[] Dps,int[] Tank,int[] Nurse)> Loadouts=new();
    public LocalCeroliTeam? Of(long character)=>_byMember.GetValueOrDefault(character);
    public LocalCeroliTeam? Get(long id)=>_byId.GetValueOrDefault(id);
    public IEnumerable<LocalCeroliTeam> All=>_byId.Values;
    public LocalCeroliTeam Create(long leader,int cfg,bool random)
    {
        Remove(leader);
        var t=new LocalCeroliTeam{Id=LocalInstanceMaps.PlayerId(leader)*10+1,Cfg=cfg,Leader=leader,Random=random};
        if(_byId.ContainsKey(t.Id))t.Id=9_000_000_000+(++_next); // the id of a team whose first leader handed over
        t.Members.Add(leader);_byId[t.Id]=t;_byMember[leader]=t;return t;
    }
    public void Add(LocalCeroliTeam t,long character){Remove(character);t.Members.Add(character);_byMember[character]=t;t.Version++;}
    // Removes a member; an empty team is dropped, a leaving leader hands over to the next member. Returns the team the member left.
    public LocalCeroliTeam? Remove(long character)
    {
        if(!_byMember.Remove(character,out var t))return null;
        t.Members.Remove(character);t.Choices.Remove(character);t.Version++;
        if(t.Members.Count==0)_byId.Remove(t.Id);
        else if(t.Leader==character)t.Leader=t.Members[0];
        return t;
    }
    public void Drop(LocalCeroliTeam t){foreach(var m in t.Members.ToArray())_byMember.Remove(m);t.Members.Clear();_byId.Remove(t.Id);t.Version++;}
}

// ---------------------------------------------------------------- run state
public sealed class LocalCeroliMember(long character,int index)
{
    public long Character {get;}=character;
    public int Index {get;}=index;
    public bool Entered {get;set;}
    public bool Left {get;set;}
    public int Hero {get;set;}
    public long Damage {get;set;}
    public double Energy {get;set;}
    public long EnergyMs {get;set;}
    public long PublicCdSec {get;set;}
    public Dictionary<int,long> CdSec {get;}=[];
    public int Job {get;set;}=2;
    public int[] Skills {get;set;}=[];
    public LocalLoot[] Loot {get;set;}=[];
    public bool Rewarded {get;set;}
}
public sealed class LocalCeroliTroop
{
    public long Id;public long Character;public int Hero;public long Units;public long MaxUnits;
    public double FromX,FromY,ToX,ToY;public long StartMs,EndMs;public int Leg;
    public string State="stationed"; // stationed | moving | fighting | returning
    public int TargetBoss=-1;public long TargetId;
    public bool Moving=>State is "moving" or "returning";
    public (double X,double Y) PositionAt(long now)
    {
        if(!Moving || EndMs<=StartMs || now>=EndMs)return Moving && now<EndMs?(FromX,FromY):(ToX,ToY);
        var f=Math.Clamp((now-StartMs)/(double)(EndMs-StartMs),0,1);
        return (FromX+(ToX-FromX)*f,FromY+(ToY-FromY)*f);
    }
}
public sealed class LocalCeroliBossState{public int Index;public long Hp;public long MaxHp;public bool Alive=true;public long KilledBy;}
public sealed class LocalCeroliRoll
{
    public int Id;public LocalLoot Loot=new(0,0,0);public long StartSec,ExpireSec;public bool Finish;public long Winner;
    public readonly Dictionary<long,(int State,int Point)> Choices=[];
    public readonly List<(long Character,int State,int Point)> Records=[];
}
public sealed class LocalCeroliRun
{
    public LocalCeroliRun(LocalCeroliStage stage,long objectBase,IReadOnlyList<long> members,long bossHp)
    {
        Stage=stage;ObjectBase=objectBase;
        for(var i=0;i<members.Count;i++)Members[members[i]]=new LocalCeroliMember(members[i],i);
        Bosses=stage.Bosses.Select((_,i)=>new LocalCeroliBossState{Index=i,Hp=bossHp,MaxHp=bossHp}).ToArray();
    }
    public LocalCeroliStage Stage {get;}
    public long ObjectBase {get;}
    public Dictionary<long,LocalCeroliMember> Members {get;}=[];
    public LocalCeroliBossState[] Bosses {get;}
    public Dictionary<long,LocalCeroliTroop> Troops {get;}=[];
    public Dictionary<int,LocalCeroliRoll> Rolls {get;}=[];
    public long CastleId=>CastleOf(0);
    public long TroopId=>TroopOf(0);
    public long CastleOf(int index)=>ObjectBase+1+index*100;
    public long TroopOf(int index)=>ObjectBase+2+index*100;
    public long BossId(int index)=>ObjectBase+10+index;
    public int TroopHero {get=>Members.Values.FirstOrDefault()?.Hero??0;set{if(Members.Values.FirstOrDefault() is { } m)m.Hero=value;}}
    public bool Entered=>Members.Values.Any(m=>m.Entered);
    public bool Started {get;set;}
    public long StartMs {get;set;}
    public bool Resolved {get;set;}
    public int NextObject {get;set;}=500;
    public int NextRoll {get;set;}
    public LocalLoot[] Loot {get;set;}=[];
}

public sealed class LocalCeroliWire(VersionedProtocolAdapter protocol,LocalCeroliStore store,LocalInstanceTransport transport,LocalInstanceRegistry instances,
    LocalCeroliTeams? sharedTeams=null)
{
    public const int TdGetInfoReq=3837,TdTeamGetInfoReq=3818,TdTeamCreateReq=3820,TdTeamJoinReq=3822,TdTeamLeaveReq=3824,TdTeamKickReq=3825,
        TdTeamDisbandReq=3826,TdMatchStartReq=3828,TdMatchChoiceReq=3831,TdTeamInviteReq=3835,TdDungeonInfoReq=3838,TdSkillsReq=3849,
        TdUpdateSkillReq=3853,TdMatchStopReq=8430,TdAddBlackListReq=3840,TdPopupReq=3841,
        TdGetPrepareInfoReq=3801,WorldStrongholdListReq=1159,FluidReq=1076,DropRollChoiceReq=3843,TdVisitWidgetReq=3846,TdUseSkillReq=3856,
        TroopStationReq=3845,MoveReq=1007,MoveStopReq=1009,MovePathReq=1010,DispatchTroopReq=1012,RecallReq=1014,CharMovePathReq=1050,
        TroopCapacityReq=1137,ReachableReq=1175,FogReq=1041,DungeonFogCells=20;
    public const int MatchStop=0,MatchMatching=1,MatchWaitReady=2,MatchReady=3;
    public const int BattleInit=0,BattleReady=1,BattleFight=2,BattleSuccess=3,BattleFail=4;
    public const int BossNotSpawn=1,BossSpawned=2,BossKilled=3;
    public const int TeamCreate=0,TeamJoin=1,TeamLeave=2,TeamLeaderChange=3,TeamKick=4,TeamDisband=5,TeamTargetChange=6,TeamStartMatch=7,TeamTimeOut=8,
        TeamMatched=9,TeamUpdateSkill=10;
    public const int RollNotChosen=1,RollAbandon=2,RollConfirm=3,RollGot=4,RollNoResult=5;
    public const int JobTank=1,JobDps=2,JobNurse=3;
    public const int CodeNoEnergy=3085,CodeSkillCd=3086,CodeNoTroop=3519;
    public static readonly string[] ApiNames=["ApiTdGetInfoReq","ApiTdTeamGetInfoReq","ApiTdTeamCreateReq","ApiTdTeamJoinReq","ApiTdTeamLeaveReq",
        "ApiTdTeamKickReq","ApiTdTeamDisbandReq","ApiTdMatchStartReq","ApiTdMatchChoiceReq","ApiTdTeamInviteReq","ApiTdDungeonInfoReq","ApiTdSkillsReq",
        "ApiTdGetPrepareInfoReq","ApiTdUpdateSkillReq","ApiTdMatchStopReq","ApiTdAddBlackListReq","ApiTdPopupReq"];
    private static readonly HashSet<int> Lobby=[TdGetInfoReq,TdTeamGetInfoReq,TdTeamCreateReq,TdTeamJoinReq,TdTeamLeaveReq,TdTeamKickReq,TdTeamDisbandReq,
        TdMatchStartReq,TdMatchChoiceReq,TdTeamInviteReq,TdDungeonInfoReq,TdSkillsReq,TdUpdateSkillReq,TdMatchStopReq,TdAddBlackListReq,TdPopupReq];
    private static long _objects;
    private readonly LocalCeroliTeams _teams=sharedTeams??LocalCeroliTeams.Shared;
    public LocalCeroliStore Store=>store;
    public LocalCeroliTeams Teams=>_teams;
    // The connection's commanders (same list as ApiHeroListAck; set by the socket); the first one leads the player's map troop.
    public Func<IReadOnlyList<IReadOnlyDictionary<string,object?>>?>? Heroes {get;set;}
    private LocalCeroliSettings S=>store.Rules.Settings;
    private LocalCeroliCombatSettings? Combat=>S.Combat;
    private byte[] Frame(string api,Dictionary<string,object?> f)=>protocol.Frame(api,f);
    private byte[] Comm(int api,int code)=>transport.CommAck(api,code);
    private static long Sec(long ms)=>ms/1000;
    private static long NowSec=>LocalInstanceMaps.NowMs/1000;
    private static long L(object? v)=>v switch{long l=>l,int i=>i,float f=>(long)f,double d=>(long)d,_=>0};
    // Map positions (own rule geometry.rowOffsetY, client test inst200-007): the client keeps the TeamDungeon in kingdom row 3
    // (KingdomGroupMgr.GetGroupRowServerNum = 3, camera range 21600..28799 via TeamDungeonHandler:ServerPosToLocalPos y + worldMaxY*3,
    // map data loaded at row 3), but builds map objects with KingdomGroupMgr:ServerToLocalPos, which leaves y unchanged, and only
    // inside the camera range (WorldMapHandler proto 383 IsInCameraRange). Every map position the server sends is therefore
    // shifted by rowOffsetY and every position the client sends is shifted back; prepareInfo (BornX/Y, CameraInit) stays relative.
    private Dictionary<string,object?> W(double x,double y)=>LocalInstanceTransport.Pos(x,y+S.RowOffsetY);
    private (double X,double Y)? In(object? v)=>Point(v) is { } p?(p.X,p.Y-S.RowOffsetY):null;
    private static (double X,double Y)? Point(object? v)=>v is IReadOnlyDictionary<string,object?> p && p.GetValueOrDefault("X") is float x && p.GetValueOrDefault("Y") is float y &&
        float.IsFinite(x) && float.IsFinite(y)?(x,y):null;
    private static double Dist((double X,double Y) a,(double X,double Y) b)=>Math.Sqrt((a.X-b.X)*(a.X-b.X)+(a.Y-b.Y)*(a.Y-b.Y));
    private static void Push(long character,byte[] bytes,Action<string>? log=null)
    {
        if(bytes.Length==0)return;
        _=Task.Run(async()=>{try{await LocalInstanceTimers.Send(character,bytes);}catch(Exception e){log?.Invoke("Ceroli push failed: "+e);}});
    }

    // Requests of this mode: the Td lobby, FluidReq "tdteam", and 3005/3010/3014 whose session is a TeamDungeon instance.
    public bool Claims(VersionedProtocolAdapter.GatewayFrame f)
    {
        if(Lobby.Contains(f.ApiId))return true;
        if(f.ApiId==FluidReq)return f.Fields?.GetValueOrDefault("Key") as string=="tdteam";
        string? session=f.ApiId switch
        {
            LocalInstanceMaps.LandDungeonMapReq or LocalInstanceMaps.ExitDungeonMapReq=>f.Fields?.GetValueOrDefault("Session") as string,
            LocalInstanceMaps.DungeonMapReq=>f.Fields?.GetValueOrDefault("Session") as string,
            _=>null
        };
        return session is not null && instances.Get(session) is {Type:LocalInstanceMaps.TypeTeamDungeon};
    }

    // A new login ends the member's part of a run (no reconnect into an instance, local-instances-v1) and its team membership.
    public byte[] Login(long character)
    {
        foreach(var i in instances.All().Where(i=>i.Type==LocalInstanceMaps.TypeTeamDungeon && i.Members.Contains(character)).ToArray())
        {
            lock(i.Gate)
            {
                i.Members.Remove(character);
                if(i.Data is LocalCeroliRun run && run.Members.TryGetValue(character,out var m))m.Left=true;
                if(i.Members.Count==0)instances.Remove(i);
            }
        }
        lock(_teams.Gate)LeaveTeam(character,null);
        return [];
    }

    public byte[] Handle(VersionedProtocolAdapter.GatewayFrame f,long account,long character,Action<string>? log=null)
    {
        var fields=f.Fields??new Dictionary<string,object?>();
        int Int(string k)=>fields.GetValueOrDefault(k) switch{int i=>i,long l=>(int)l,_=>0};
        switch(f.ApiId)
        {
            // A running dungeon is reported like the original (Dungeon field); the 3844 path never auto-starts (HandleTdUpdateEx false).
            case TdGetInfoReq:return Frame("ApiTdGetInfoAck",Info(character,instances.OfMember(character,LocalInstanceMaps.TypeTeamDungeon),true));
            case TdTeamGetInfoReq:
            {
                var r=new Dictionary<string,object?>{["Code"]=LocalInstanceMaps.CodeOk};
                lock(_teams.Gate)if(_teams.Of(character) is { } t)r["Info"]=TeamInfo(t);
                return Frame("ApiTdTeamGetInfoAck",r);
            }
            case TdTeamCreateReq:
            {
                var cfg=Int("TargetId");
                if(!store.Rules.Stages.ContainsKey(cfg) || !S.Stages.Contains(cfg))return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                lock(_teams.Gate)
                {
                    LeaveTeam(character,log);
                    var t=_teams.Create(character,cfg,false);
                    log?.Invoke($"Ceroli team created: stage {cfg}, team {t.Id}");
                    return Frame("ApiTdTeamCreateAck",new(){["Info"]=TeamInfo(t)});
                }
            }
            case TdMatchStartReq:
            {
                lock(_teams.Gate)
                {
                    if(_teams.Of(character) is not { } t)
                    {
                        var cfg=Int("TargetId");
                        if(!store.Rules.Stages.ContainsKey(cfg) || !S.Stages.Contains(cfg))return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                        t=_teams.Create(character,cfg,fields.GetValueOrDefault("Random") is true);
                        log?.Invoke($"Ceroli random team: stage {cfg}, team {t.Id}");
                    }
                    if(t.Leader!=character || t.Match!=MatchStop)return Comm(f.ApiId,LocalInstanceMaps.Forbid);
                    return MatchStart(t,character,log);
                }
            }
            case TdMatchStopReq:
            {
                lock(_teams.Gate)
                {
                    if(_teams.Of(character) is not {Match:MatchMatching} t)return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                    t.Match=MatchStop;t.Version++;
                    log?.Invoke($"Ceroli match stopped: team {t.Id}");
                    var update=TeamUpdate(t,TeamTargetChange);
                    foreach(var m in t.Members.Where(m=>m!=character))Push(m,update,log);
                    return update.Concat(Comm(f.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
                }
            }
            case TdMatchChoiceReq:
            {
                lock(_teams.Gate)
                {
                    if(_teams.Of(character) is not { } t || t.Match!=MatchWaitReady)return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                    if(fields.GetValueOrDefault("Confirm") is not true)
                    {
                        log?.Invoke($"Ceroli ready refused: team {t.Id}");
                        var stop=Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=new Dictionary<string,object?>{["State"]=MatchStop,["Choices"]=Array.Empty<object>()}});
                        _teams.Remove(character);
                        if(t.Members.Count>0)
                        {
                            t.Match=MatchStop;t.Choices.Clear();
                            var left=TeamUpdate(t,TeamLeave,[character]);
                            foreach(var m in t.Members)Push(m,left,log);
                        }
                        return Comm(f.ApiId,LocalInstanceMaps.CodeOk).Concat(stop).ToArray();
                    }
                    t.Choices[character]=true;
                    log?.Invoke($"Ceroli ready: team {t.Id}, {t.Choices.Count(c=>c.Value)}/{t.Members.Count}");
                    if(t.Members.Any(m=>!t.Choices.GetValueOrDefault(m)))
                    {
                        var info=Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=MatchInfo(t)});
                        foreach(var m in t.Members.Where(m=>m!=character))Push(m,info,log);
                        return Comm(f.ApiId,LocalInstanceMaps.CodeOk).Concat(info).ToArray();
                    }
                    return Comm(f.ApiId,LocalInstanceMaps.CodeOk).Concat(StartRun(t,character,log)).ToArray();
                }
            }
            case TdTeamLeaveReq:
                lock(_teams.Gate)LeaveTeam(character,log);
                return Comm(f.ApiId,LocalInstanceMaps.CodeOk);
            case TdTeamDisbandReq:
            {
                lock(_teams.Gate)
                {
                    if(_teams.Of(character) is { } t && t.Leader==character && t.Members.Count>1)
                    {
                        var disband=Frame("ApiTdTeamInfoUpdateNtf",new(){["Type"]=TeamDisband,["KickIds"]=Array.Empty<object>()});
                        foreach(var m in t.Members.Where(m=>m!=character))Push(m,disband,log);
                        _teams.Drop(t);
                        log?.Invoke($"Ceroli team disbanded: team {t.Id}");
                    }
                    else LeaveTeam(character,log);
                }
                return Comm(f.ApiId,LocalInstanceMaps.CodeOk);
            }
            case TdTeamJoinReq:
            {
                lock(_teams.Gate)
                {
                    var t=_teams.Get(L(fields.GetValueOrDefault("TeamId")));
                    if(t is null || t.Members.Count==0)return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                    if(t.Members.Contains(character))return TeamUpdate(t,TeamJoin).Concat(Comm(f.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
                    if(t.Match!=MatchStop || t.Members.Count>=store.Rules.Stages[t.Cfg].MemberCnt || instances.OfMember(character,LocalInstanceMaps.TypeTeamDungeon) is not null)
                    {
                        log?.Invoke($"Ceroli team join refused: team {t.Id} ({t.Members.Count}/{store.Rules.Stages[t.Cfg].MemberCnt}, match {t.Match})");
                        return Comm(f.ApiId,LocalInstanceMaps.Forbid);
                    }
                    LeaveTeam(character,log);
                    _teams.Add(t,character);
                    log?.Invoke($"Ceroli team join: character {character} joins team {t.Id} ({t.Members.Count}/{store.Rules.Stages[t.Cfg].MemberCnt})");
                    var update=TeamUpdate(t,TeamJoin);
                    foreach(var m in t.Members.Where(m=>m!=character))Push(m,update,log);
                    // The join callback opens TeamDungeonTeamManage, which closes without CurTeamInfo: the team info comes first.
                    return update.Concat(Comm(f.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
                }
            }
            case TdTeamKickReq:
            {
                lock(_teams.Gate)
                {
                    var target=L(fields.GetValueOrDefault("PlayerId"))-1_000_000;
                    if(_teams.Of(character) is not { } t || t.Leader!=character || target==character || !t.Members.Contains(target) || t.Match!=MatchStop)
                        return Comm(f.ApiId,LocalInstanceMaps.Forbid);
                    _teams.Remove(target);
                    var kick=TeamUpdate(t,TeamKick,[target]);
                    Push(target,kick,log);
                    foreach(var m in t.Members.Where(m=>m!=character))Push(m,kick,log);
                    log?.Invoke($"Ceroli team kick: character {target} from team {t.Id}");
                    return kick.Concat(Comm(f.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
                }
            }
            case TdTeamInviteReq:
            {
                lock(_teams.Gate)
                {
                    if(_teams.Of(character) is not { } t)return Comm(f.ApiId,LocalInstanceMaps.BadParam);
                    t.InviteTimeSec=NowSec;t.Version++;
                    log?.Invoke($"Ceroli invite shared: team {t.Id}, stage {t.Cfg}");
                    return Frame("ApiTdTeamInviteAck",new(){["Info"]=TeamInfo(t)});
                }
            }
            case TdDungeonInfoReq:
            {
                var running=instances.OfMember(character,LocalInstanceMaps.TypeTeamDungeon);
                var ntf=new Dictionary<string,object?>();
                if(running is not null)ntf["Dungeon"]=transport.DungeonInfo(running,running.EndMs);
                return Comm(f.ApiId,LocalInstanceMaps.CodeOk).Concat(Frame("ApiTdDungeonInfoNtf",ntf)).ToArray();
            }
            case TdAddBlackListReq or TdPopupReq:return Comm(f.ApiId,LocalInstanceMaps.CodeOk);
            case TdSkillsReq:return Comm(f.ApiId,LocalInstanceMaps.CodeOk).Concat(Frame("ApiTdSkillsNtf",SkillsNtf(character))).ToArray();
            case TdUpdateSkillReq:return UpdateSkills(fields,character,log);
            case FluidReq:return Frame("ApiFluidAck",new(){["Key"]="tdteam",["Cur"]=1,["Max"]=100});
            case LocalInstanceMaps.LandDungeonMapReq:
            {
                var instance=instances.Get((string)fields["Session"]!)!;
                if(!instance.Members.Contains(character))return Comm(f.ApiId,LocalInstanceMaps.NotInThisDungeon);
                return Frame("ApiLandDungeonMapAck",new(){["StartTime"]=instance.StartMs,["EndTime"]=instance.EndMs});
            }
            case LocalInstanceMaps.ExitDungeonMapReq:
            {
                var instance=instances.Get((string)fields["Session"]!)!;
                if(!instance.Members.Contains(character))return Comm(f.ApiId,LocalInstanceMaps.NotInThisDungeon);
                lock(instance.Gate)
                {
                    instance.Members.Remove(character);
                    if(instance.Data is LocalCeroliRun run)
                    {
                        if(run.Members.TryGetValue(character,out var m))m.Left=true;
                        if(instance.Members.Count==0)foreach(var roll in run.Rolls.Values.Where(r=>!r.Finish).ToArray())FinishRoll(instance,run,roll,log);
                    }
                    if(instance.Members.Count==0)instances.Remove(instance);
                }
                lock(_teams.Gate)if(_teams.Of(character) is { } t && t.Session==instance.Session)_teams.Remove(character);
                log?.Invoke("Ceroli run left: stage "+instance.CfgId);
                // Back in the lobby: no team, stage states updated (TdUpdateNtf without Dungeon).
                return Comm(f.ApiId,LocalInstanceMaps.CodeOk)
                    .Concat(Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=new Dictionary<string,object?>{["State"]=MatchStop,["Choices"]=Array.Empty<object>()}}))
                    .Concat(Frame("ApiTdUpdateNtf",Info(character,null,false))).ToArray();
            }
            case LocalInstanceMaps.DungeonMapReq:
            {
                var message=transport.Unwrap(f);
                var instance=instances.Get(message.Session)!;
                if(!instance.Members.Contains(character))
                    return transport.Wrap(message.Session,Comm(message.Inner.ApiId,LocalInstanceMaps.NotInThisDungeon));
                byte[] inner;
                var broadcast=new List<byte[]>();
                lock(instance.Gate)inner=Nested(instance,(LocalCeroliRun)instance.Data!,message.Inner,character,log,broadcast);
                if(broadcast.Count>0)
                {
                    var bytes=transport.Wrap(instance.Session,broadcast.SelectMany(b=>b).ToArray());
                    foreach(var m in OnMap(instance,(LocalCeroliRun)instance.Data!).Where(m=>m!=character).ToArray())Push(m,bytes,log);
                }
                return transport.Wrap(message.Session,inner);
            }
        }
        throw new InvalidOperationException("Not a Ceroli request");
    }

    // ---------------------------------------------------------------- lobby: matching and teams
    private byte[] MatchStart(LocalCeroliTeam t,long character,Action<string>? log)
    {
        var max=store.Rules.Stages[t.Cfg].MemberCnt;
        if(t.Members.Count<2)
        {
            // Own rule (random match): a waiting team of the same stage with room takes this player's team in.
            var partner=_teams.All.Where(w=>w!=t && w.Match==MatchMatching && w.Cfg==t.Cfg && w.Members.Count+t.Members.Count<=max).OrderBy(w=>w.MatchStartMs).FirstOrDefault();
            if(partner is not null)
            {
                foreach(var m in t.Members.ToArray())_teams.Add(partner,m);
                log?.Invoke($"Ceroli random match: character {character} matched into team {partner.Id} ({partner.Members.Count}/{max})");
                return WaitReady(partner,character,log,TeamMatched);
            }
            if(S.Team.RandomWaitSeconds>0)
            {
                t.Match=MatchMatching;t.MatchStartMs=LocalInstanceMaps.NowMs;t.Version++;
                var version=t.Version;
                log?.Invoke($"Ceroli random match: team {t.Id} waits up to {S.Team.RandomWaitSeconds}s for players (stage {t.Cfg})");
                _=Task.Run(async()=>
                {
                    await Task.Delay(TimeSpan.FromSeconds(S.Team.RandomWaitSeconds));
                    byte[] bytes;long[] to;
                    lock(_teams.Gate)
                    {
                        if(t.Version!=version || t.Match!=MatchMatching || t.Members.Count==0)return;
                        log?.Invoke($"Ceroli random match: no partner for team {t.Id}, the team starts with {t.Members.Count} member(s)");
                        t.Match=MatchWaitReady;t.Choices.Clear();t.Version++;
                        bytes=Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=MatchInfo(t)});to=t.Members.ToArray();
                    }
                    foreach(var m in to)await LocalInstanceTimers.Send(m,bytes);
                });
                return Frame("ApiTdMatchStartAck",new(){["Team"]=TeamInfo(t)}).Concat(Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=MatchInfo(t)})).ToArray();
            }
        }
        return WaitReady(t,character,log,null);
    }
    private byte[] WaitReady(LocalCeroliTeam t,long character,Action<string>? log,int? pushType)
    {
        t.Match=MatchWaitReady;t.Choices.Clear();t.Version++;
        log?.Invoke($"Ceroli match ready check: team {t.Id}, {t.Members.Count} member(s)");
        var info=Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=MatchInfo(t)});
        var others=(pushType is { } type?TeamUpdate(t,type):Array.Empty<byte>()).Concat(info).ToArray();
        foreach(var m in t.Members.Where(m=>m!=character))Push(m,others,log);
        if(S.Team.ReadySeconds>0 && t.Members.Count>1)
        {
            var version=t.Version;
            _=Task.Run(async()=>
            {
                await Task.Delay(TimeSpan.FromSeconds(S.Team.ReadySeconds));
                var sends=new List<(long,byte[])>();
                lock(_teams.Gate)
                {
                    if(t.Version!=version || t.Match!=MatchWaitReady)return;
                    var late=t.Members.Where(m=>!t.Choices.GetValueOrDefault(m)).ToArray();
                    log?.Invoke($"Ceroli ready timeout: team {t.Id}, {late.Length} member(s) without Ready leave the team");
                    foreach(var m in late)_teams.Remove(m);
                    t.Match=MatchStop;t.Choices.Clear();t.Version++;
                    var timeout=TeamUpdate(t,TeamTimeOut,late);
                    foreach(var m in late.Concat(t.Members))sends.Add((m,timeout));
                }
                foreach(var (m,b) in sends)await LocalInstanceTimers.Send(m,b);
            });
        }
        return Frame("ApiTdMatchStartAck",new(){["Team"]=TeamInfo(t)}).Concat(pushType is { } own?TeamUpdate(t,own):Array.Empty<byte>()).Concat(info).ToArray();
    }
    // All members ready: one instance for the whole team; each member gets 3832 Ready before the plain 3804 Running.
    private byte[] StartRun(LocalCeroliTeam t,long character,Action<string>? log)
    {
        foreach(var m in t.Members)instances.EndForMember(m,LocalInstanceMaps.TypeTeamDungeon);
        var stage=store.Rules.Stages[t.Cfg];
        var instance=instances.Create(LocalInstanceMaps.TypeTeamDungeon,t.Cfg,t.Leader);
        foreach(var m in t.Members)instance.Members.Add(m);
        instance.State=LocalInstanceMaps.StateRunning;
        instance.StartMs=LocalInstanceMaps.NowMs;instance.EndMs=instance.StartMs+stage.GameTime*1000L;
        var hp=Combat?.BossHp??1;
        if(S.Legend is { } legend && legend.Stage==t.Cfg)hp=(long)Math.Max(1,hp*legend.BossHpFactor);
        var run=new LocalCeroliRun(stage,9_100_000_000_000+Interlocked.Increment(ref _objects)*1000,t.Members,hp);
        foreach(var m in run.Members.Values)
        {
            var (job,skills)=Loadout(m.Character);m.Job=job;m.Skills=skills;
            m.Energy=Combat?.EnergyStart??0;m.EnergyMs=instance.StartMs;
        }
        instance.Data=run;
        t.Match=MatchReady;t.Session=instance.Session;t.Version++;
        var names=string.Join(",",t.Members.Select(m=>store.Player?.Invoke(m).Name??m.ToString(CultureInfo.InvariantCulture)));
        log?.Invoke($"Ceroli run started: stage {t.Cfg}, {t.Members.Count} member(s) [{names}]");
        // Order matters: HandleTdUpdateEx starts the dungeon only when the team's match state is already TdReady.
        byte[] For(long m)=>Frame("ApiTdMatchInfoUpdateNtf",new(){["Info"]=MatchInfo(t)}).Concat(Frame("ApiTdUpdateNtf",Info(m,instance,false))).ToArray();
        foreach(var m in t.Members.Where(m=>m!=character))Push(m,For(m),log);
        return For(character);
    }
    private void LeaveTeam(long character,Action<string>? log)
    {
        if(_teams.Of(character) is not { } t)return;
        var wasLeader=t.Leader==character;
        _teams.Remove(character);
        if(t.Members.Count==0)return;
        if(t.Match is MatchMatching or MatchWaitReady){t.Match=MatchStop;t.Choices.Clear();}
        var update=TeamUpdate(t,wasLeader?TeamLeaderChange:TeamLeave,[character]);
        foreach(var m in t.Members)Push(m,update,log);
        log?.Invoke($"Ceroli team leave: character {character} left team {t.Id} ({t.Members.Count} left)");
    }
    private byte[] TeamUpdate(LocalCeroliTeam t,int type,long[]? kicked=null)=>Frame("ApiTdTeamInfoUpdateNtf",new()
        {["Type"]=type,["Info"]=TeamInfo(t),["KickIds"]=(kicked??[]).Select(k=>(object)LocalInstanceMaps.PlayerId(k)).ToArray()});

    // ---------------------------------------------------------------- lobby: skills (TdSkillsNtf / TdUpdateSkillReq)
    private (int Job,int[] Skills) Loadout(long character)
    {
        var (job,dps,tank,nurse)=_teams.Loadouts.GetOrAdd(character,_=>(JobDps,DefaultSkills(JobDps),DefaultSkills(JobTank),DefaultSkills(JobNurse)));
        return (job,job switch{JobTank=>tank,JobNurse=>nurse,_=>dps});
    }
    private static int[] TypesOf(int job)=>job switch{JobTank=>[11,12,99],JobNurse=>[31,32,99],_=>[21,22,99]};
    private int[] DefaultSkills(int job)
    {
        if(job==JobDps && Combat is { } c)return c.DpsSkills;
        return TypesOf(job).Select(t=>store.Rules.Skills.Values.Where(s=>s.Type==t).OrderBy(s=>s.Id).Select(s=>s.Id).FirstOrDefault()).Where(id=>id>0).ToArray();
    }
    private Dictionary<string,object?> SkillsNtf(long character)
    {
        if(store.Rules.Skills.Count==0)return new(){["AvailableSkills"]=Array.Empty<object>(),["EquipSkills"]=Array.Empty<object>(),["Jobs"]=Array.Empty<object>()};
        var (job,_)=Loadout(character);
        var (_,dps,tank,nurse)=_teams.Loadouts[character];
        var chapters=store.Rules.Stages.Values.Select(s=>s.Chapter).Distinct().OrderBy(c=>c).ToArray();
        var refresh=Sec(store.States(character).Select(s=>s.PeriodEndMs).DefaultIfEmpty(store.NowMs+86_400_000).Min());
        object JobSkills(int j,int[] ids)=>new Dictionary<string,object?>{["Job"]=j,["SkillIds"]=ids.Cast<object>().ToArray()};
        return new()
        {
            ["AvailableSkills"]=chapters.Select(c=>(object)new Dictionary<string,object?>
            {
                ["ChapterId"]=c,["RefreshTime"]=refresh,["Episode"]=1,
                ["Skills"]=store.Rules.Skills.Values.OrderBy(s=>s.Id).Select((s,i)=>(object)new Dictionary<string,object?>{["SkillType"]=s.Type,["SkillId"]=s.Id,["Index"]=i+1}).ToArray()
            }).ToArray(),
            ["EquipSkills"]=chapters.Select(c=>(object)new Dictionary<string,object?>{["ChapterId"]=c,
                ["JobSkills"]=new[]{JobSkills(JobTank,tank),JobSkills(JobDps,dps),JobSkills(JobNurse,nurse)}}).ToArray(),
            ["Jobs"]=chapters.Select(c=>(object)new Dictionary<string,object?>{["ChapterId"]=c,["Job"]=job}).ToArray()
        };
    }
    private byte[] UpdateSkills(IReadOnlyDictionary<string,object?> fields,long character,Action<string>? log)
    {
        if(store.Rules.Skills.Count==0)return Comm(TdUpdateSkillReq,LocalInstanceMaps.Forbid);
        var chapter=(int)L(fields.GetValueOrDefault("ChapterId"));
        var job=(int)L(fields.GetValueOrDefault("Job"));
        if(job is <JobTank or >JobNurse)return Comm(TdUpdateSkillReq,LocalInstanceMaps.BadParam);
        _=Loadout(character);
        var current=_teams.Loadouts[character];
        foreach(var js in (fields.GetValueOrDefault("JobSkills") as IEnumerable)?.OfType<IReadOnlyDictionary<string,object?>>()??[])
        {
            var j=(int)L(js.GetValueOrDefault("Job"));
            var ids=(js.GetValueOrDefault("SkillIds") as IEnumerable)?.Cast<object?>().Select(x=>(int)L(x)).Where(x=>x>0).Distinct().ToArray()??[];
            // Own rule: at most one skill per slot type of the job (main, sub, common).
            if(j is <JobTank or >JobNurse || ids.Length>3 || ids.Any(id=>!store.Rules.Skills.TryGetValue(id,out var k) || !TypesOf(j).Contains(k.Type)) ||
               ids.Select(id=>store.Rules.Skills[id].Type).Distinct().Count()!=ids.Length)
                return Comm(TdUpdateSkillReq,LocalInstanceMaps.BadParam);
            current=j switch{JobTank=>current with{Tank=ids},JobNurse=>current with{Nurse=ids},_=>current with{Dps=ids}};
        }
        current=current with{Job=job};
        _teams.Loadouts[character]=current;
        log?.Invoke($"Ceroli skills set: job {job}, skills [{string.Join(",",Loadout(character).Skills)}]");
        object JobSkills(int j,int[] ids)=>new Dictionary<string,object?>{["Job"]=j,["SkillIds"]=ids.Cast<object>().ToArray()};
        return Frame("ApiTdUpdateSkillAck",new()
        {
            ["Skills"]=new Dictionary<string,object?>{["ChapterId"]=chapter,["JobSkills"]=new[]{JobSkills(JobTank,current.Tank),JobSkills(JobDps,current.Dps),JobSkills(JobNurse,current.Nurse)}},
            ["Job"]=new Dictionary<string,object?>{["ChapterId"]=chapter,["Job"]=job}
        });
    }

    // ---------------------------------------------------------------- map
    // Map scale (client test inst200-010): the dungeon camera shows about 88 x 55 map units and a drag moves it ~27 units, zoom is
    // fixed by the client (SetCustomCameraRange dxf showbuild+1..2700, not by 3802). Own rule: cities 24 units apart, the troop
    // 8 units beside its city, bosses within ~40 units (geometry), marches stop 6 units before a boss.
    public const double MemberSpacing=24,TroopOffset=8,BossReach=12,ApproachDistance=6;
    private (double X,double Y) Born(int index)=>(S.BornX+index*MemberSpacing,S.BornY);
    private (double X,double Y) Home(int index){var (x,y)=Born(index);return (x+TroopOffset,y+TroopOffset);}
    private (double X,double Y) BossPos(int index)=>S.Bosses[index];

    private byte[] Nested(LocalInstance instance,LocalCeroliRun run,VersionedProtocolAdapter.GatewayFrame inner,long character,Action<string>? log,List<byte[]> broadcast)
    {
        var f=inner.Fields??new Dictionary<string,object?>();
        var me=run.Members.GetValueOrDefault(character);
        var now=LocalInstanceMaps.NowMs;
        switch(inner.ApiId)
        {
            case LocalInstanceMaps.EnterDungeonMapReq:
            {
                if(me is null)return Comm(inner.ApiId,LocalInstanceMaps.NotInThisDungeon);
                var tick=LocalInstanceTransport.Tick(instance);
                var first=!me.Entered;
                if(first)
                {
                    me.Hero=FirstHero();me.Entered=true;
                    var home=Home(me.Index);
                    run.Troops[run.TroopOf(me.Index)]=new LocalCeroliTroop{Id=run.TroopOf(me.Index),Character=character,Hero=me.Hero,Units=1000,MaxUnits=1000,
                        FromX=home.X,FromY=home.Y,ToX=home.X,ToY=home.Y,StartMs=now,EndMs=now};
                }
                var squares=run.Bosses.Where(b=>b.Alive).Select(b=>(object)BossSquare(run,b,tick))
                    .Concat(run.Troops.Values.Select(t=>(object)TroopSquare(run,t,now)));
                var map=transport.WorldMap(run.Stage.Map,tick,squares);
                map["Castle"]=Castle(run,me);
                var ack=new Dictionary<string,object?>
                {
                    ["WorldMap"]=map,["TS"]=now,["InitPos"]=W(Born(me.Index).X,Born(me.Index).Y),["DungeonId"]=run.Stage.Id
                };
                if(run.Stage.HeroMode && S.Legend is { } legend)ack["HeroMode"]=HeroModeSkills(legend);
                var reply=Frame("ApiEnterDungeonMapAck",ack).Concat(TroopIndex(run,character,now)).ToArray();
                if(first)
                {
                    log?.Invoke($"Ceroli troop on the map: character {character} (member {me.Index+1}/{run.Members.Count}), troop {run.TroopOf(me.Index)}, commander {me.Hero}");
                    if(!run.Started)
                    {
                        // Battle begins with the first member on the map: all bosses spawned; result after resultDelaySeconds (or when all
                        // bosses fall in combat).
                        run.Started=true;run.StartMs=now;
                        reply=reply.Concat(Battle(run,character,BattleReady)).ToArray();
                        if(Combat is null)ScheduleResult(instance,run,log);else ScheduleCombat(instance,run,log);
                    }
                    else reply=reply.Concat(Battle(run,character,run.Resolved?BattleSuccess:BattleFight)).ToArray();
                    broadcast.Add(Frame("ApiSquareUpdateNtf",new(){["Square"]=TroopSquare(run,run.Troops[run.TroopOf(me.Index)],now),["Tick"]=tick}));
                    broadcast.Add(CastleUpdate(run,me,tick));
                    broadcast.Add(Battle(run,0,run.Resolved?BattleSuccess:run.Members.Count>1 && run.Members.Values.Count(m=>m.Entered)>1?BattleFight:BattleReady));
                }
                if(Combat is not null)reply=reply.Concat(BattleSkills(run,me,now)).ToArray();
                // The other members' cities: ApiCastleUpdateNtf {Castle} (MapCastle, like the kingdom map world pump). A city must not be a
                // MapSquare of char type 3: WorldMapHandler builds its guard tower from the square (proto 200, content.HP) and B's client
                // crashed on that (client test inst200-001, WorldMapHandler.lua:5662 "attempt to index local 'content'").
                foreach(var other in run.Members.Values.Where(m=>m.Entered && m.Character!=character).OrderBy(m=>m.Index))reply=reply.Concat(CastleUpdate(run,other,tick)).ToArray();
                return reply;
            }
            case TdGetPrepareInfoReq:
            {
                var (bx,by)=me is null?(S.BornX,S.BornY):Born(me.Index);
                return Frame("ApiTdGetPrepareInfoAck",new()
                {
                    ["Width"]=S.WidthTiles,["Height"]=S.HeightTiles,["CameraWidth"]=S.WidthTiles,["CameraHeight"]=S.HeightTiles,
                    ["CameraInitX"]=(float)bx,["CameraInitY"]=(float)by,["BornX"]=(float)bx,["BornY"]=(float)by,["SavePoint"]=1
                }).Concat(TroopIndex(run,character,now)).ToArray();
            }
            // The troop index again after the scene has loaded (1159 comes once then): frames batched with 3009 may be dropped
            // while the client loads the map.
            case WorldStrongholdListReq:return Frame("ApiWorldStrongholdListAck",new(){["List"]=Array.Empty<object>(),["ABList"]=Array.Empty<object>()})
                .Concat(TroopIndex(run,character,now)).ToArray();
            // Map objects come from the view reply, not from 3009: DungeonHandler.InitDungeonMapObjs (the only consumer of the 3009
            // Squares) is called by ScenarioMgr alone; the TeamDungeon builds its objects like the kingdom map from ApiWorldMapNtf
            // {Castles, Squares, View, Tick, Level} answering 1004 (as the Ark battlefield, client-verified). Client test inst200-009
            // (probe dungeon-objs): with a bare CommAck WorldMgr.allObjs held only leftover kingdom objects, the dungeon stayed empty.
            case LocalInstanceMaps.UpdateViewReq:
            {
                if(me is null)return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
                var view=f.GetValueOrDefault("Pos") as IReadOnlyDictionary<string,object?>;
                var tick=LocalInstanceTransport.Tick(instance);
                var ntf=new Dictionary<string,object?>
                {
                    ["Castles"]=run.Members.Values.Where(m=>m.Entered && !m.Left).OrderBy(m=>m.Index).Select(m=>(object)Castle(run,m)).ToArray(),
                    ["Squares"]=run.Bosses.Where(b=>b.Alive).Select(b=>(object)BossSquare(run,b,tick)).Concat(run.Troops.Values.Select(t=>(object)TroopSquare(run,t,now))).ToArray(),
                    ["View"]=view is null?W(Born(me.Index).X,Born(me.Index).Y):new Dictionary<string,object?>(view),
                    ["Tick"]=tick,["Level"]=f.GetValueOrDefault("Level") is int level?level:1,["RemoveList"]=Array.Empty<object>(),["RemoveOld"]=false
                };
                log?.Invoke($"Ceroli view: {view?.GetValueOrDefault("X")}:{view?.GetValueOrDefault("Y")}, {((object[])ntf["Castles"]!).Length} castle(s), {((object[])ntf["Squares"]!).Length} square(s)");
                return Frame("ApiWorldMapNtf",ntf).Concat(Comm(inner.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
            }
            case MovePathReq:
            {
                var (src,dst)=(In(f.GetValueOrDefault("Src")),In(f.GetValueOrDefault("Dst")));
                return Frame("ApiMovePathAck",new(){["Path"]=src is { } a && dst is { } b?new object[]{W(a.X,a.Y),W(b.X,b.Y)}:Array.Empty<object>()});
            }
            case CharMovePathReq:
            {
                (double X,double Y)? At(object? id,object? pos)
                {
                    var cid=L(id);
                    if(cid>0)
                    {
                        if(run.Troops.TryGetValue(cid,out var t))return t.PositionAt(now);
                        for(var i=0;i<run.Bosses.Length;i++)if(run.BossId(i+1)==cid)return BossPos(i);
                        foreach(var m in run.Members.Values)if(run.CastleOf(m.Index)==cid)return Born(m.Index);
                    }
                    return In(pos);
                }
                var (src,dst)=(At(f.GetValueOrDefault("SrcCharId"),f.GetValueOrDefault("Src")),At(f.GetValueOrDefault("DstCharId"),f.GetValueOrDefault("Dst")));
                return Frame("ApiCharMovePathAck",new(){["Path"]=src is { } a && dst is { } b?new object[]{W(a.X,a.Y),W(b.X,b.Y)}:Array.Empty<object>()});
            }
            case TroopCapacityReq:
            {
                var id=L(f.GetValueOrDefault("CharId"));
                return Frame("ApiGetCharTroopCapacityAck",new(){["Id"]=id,["Capacity"]=1_000_000L,["UsedCount"]=run.Troops.TryGetValue(id,out var t)?t.Units:0L});
            }
            case ReachableReq:return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
            // Dungeon fog (client test inst200-005, probe dungeon-state: objects created, FogMgr.m_isInit false, map shown as plain
            // ground): TeamDungeonMgr.LoadDungeonMap -> FogMgr:OnEnterDungeon (proto 10: Clear, ChangeMapSize(20), RequestInitDatas
            // = 1041 with the session) -> HandleFogInfoNewNtf (proto 57: InitFogSystem(MAP_SIZE, Unlocked), m_isInit). Without it the
            // whole dungeon stays under fog, which hides terrain and objects. MAP_SIZE is 20 cells of MAP_PIXEL_SIZE 360 (= 7200);
            // ServerId equal to the own server keeps that size. Own rule (fogOpen): every cell open.
            case FogReq when S.FogOpen:
                log?.Invoke($"Ceroli fog: open {DungeonFogCells}x{DungeonFogCells} raster sent");
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk).Concat(Frame("ApiFogInfoNewNtf",new()
                {
                    ["FogTileSize"]=360,["Unlocked"]=LocalFogGeometry.AllOpen(DungeonFogCells),["ServerId"]=1,
                    ["Width"]=LocalFogGeometry.WorldExtent,["Height"]=LocalFogGeometry.WorldExtent
                })).ToArray();
            case TdVisitWidgetReq:
                log?.Invoke($"Ceroli widget visited: {L(f.GetValueOrDefault("CharId"))}");
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk).Concat(Frame("ApiTdVisitInfoNtf",new(){["Widgets"]=new object[]{L(f.GetValueOrDefault("CharId"))}})).ToArray();
        }
        if(Combat is { } combat && me is not null)
        {
            var handled=Play(instance,run,me,inner,combat,now,log,broadcast);
            if(handled is not null)return handled;
        }
        // Own rule: anything else inside the dungeon is acknowledged without effect (logged for the catalogue of client requests).
        log?.Invoke($"Ceroli unhandled: API {inner.ApiId} ({inner.ApiName})");
        return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
    }

    // Map pushes go only to members on the map (entered, not left): a member still loading the scene must not get session objects
    // before its own 3009 (client test inst200-001: B crashed on a pushed city square of A before entering).
    private static long[] OnMap(LocalInstance i,LocalCeroliRun run)=>i.Members.Where(m=>run.Members.TryGetValue(m,out var x) && x.Entered && !x.Left).ToArray();

    // ---------------------------------------------------------------- combat (local-ceroli-v2, ceroli.combat)
    private byte[]? Play(LocalInstance instance,LocalCeroliRun run,LocalCeroliMember me,VersionedProtocolAdapter.GatewayFrame inner,LocalCeroliCombatSettings combat,
        long now,Action<string>? log,List<byte[]> broadcast)
    {
        var f=inner.Fields??new Dictionary<string,object?>();
        var tick=LocalInstanceTransport.Tick(instance);
        int? BossAt(long targetId,(double X,double Y)? dst)
        {
            for(var i=0;i<run.Bosses.Length;i++)if(run.Bosses[i].Alive && run.BossId(i+1)==targetId)return i;
            if(dst is { } d)for(var i=0;i<run.Bosses.Length;i++)if(run.Bosses[i].Alive && Dist(d,BossPos(i))<=BossReach)return i;
            return null;
        }
        switch(inner.ApiId)
        {
            case MoveReq or DispatchTroopReq:
            {
                var dst=In(f.GetValueOrDefault("Dst"));
                var target=BossAt(L(f.GetValueOrDefault("TargetId")),dst);
                LocalCeroliTroop? t;
                if(inner.ApiId==MoveReq)
                {
                    if(!run.Troops.TryGetValue(L(f.GetValueOrDefault("TroopId")),out t) || t.Character!=me.Character || run.Resolved)
                        return Frame("ApiMoveAck",new(){["Dst"]=W(dst?.X??0,dst?.Y??0),["Troops"]=Array.Empty<object>()});
                }
                else
                {
                    var units=(f.GetValueOrDefault("Units") as IEnumerable)?.OfType<IReadOnlyDictionary<string,object?>>().Sum(u=>L(u.GetValueOrDefault("Count")))??0;
                    var hero=(f.GetValueOrDefault("Heros") as IEnumerable)?.OfType<IReadOnlyDictionary<string,object?>>().Select(h=>(int)L(h.GetValueOrDefault("HeroId"))).FirstOrDefault(h=>h>0)??0;
                    if(run.Resolved || units<=0 || run.Troops.Values.Count(x=>x.Character==me.Character)>=3)
                        return Frame("ApiDispatchTroopAck",new(){["Code"]=run.Resolved?LocalInstanceMaps.StateForbidApi:LocalInstanceMaps.Forbid,["Dst"]=W(dst?.X??0,dst?.Y??0)});
                    var home=Born(me.Index);
                    t=new LocalCeroliTroop{Id=run.ObjectBase+run.NextObject++,Character=me.Character,Hero=hero>0?hero:me.Hero,Units=Math.Min(units,100_000),MaxUnits=Math.Min(units,100_000),
                        FromX=home.X,FromY=home.Y,ToX=home.X,ToY=home.Y,StartMs=now,EndMs=now};
                    run.Troops[t.Id]=t;
                }
                if(target is null && dst is null)return Frame("ApiMoveAck",new(){["Dst"]=W(0,0),["Troops"]=Array.Empty<object>()});
                var from=t.PositionAt(now);
                (double X,double Y) to=target is { } b?ApproachPoint(from,BossPos(b)):(Math.Clamp(dst!.Value.X,1,S.WidthTiles*180-1),Math.Clamp(dst.Value.Y,1,S.HeightTiles*180-1));
                Leg(t,from,to,now,"moving",combat);
                t.TargetBoss=target??-1;t.TargetId=target is { } bi?run.BossId(bi+1):0;
                log?.Invoke($"Ceroli march {t.Id}: to {(target is { } x?"boss "+(x+1):"a point")}, arrival in {(t.EndMs-now)/1000}s");
                var update=Frame("ApiSquareUpdateNtf",new(){["Square"]=TroopSquare(run,t,now),["Tick"]=tick});
                broadcast.Add(update);
                var head=inner.ApiId==MoveReq
                    ?Frame("ApiMoveAck",new(){["Dst"]=W(to.X,to.Y),["Troops"]=new object[]{new Dictionary<string,object?>
                        {["TroopId"]=t.Id,["SameTagert"]=false,["Src"]=W(from.X,from.Y),["IsStraight"]=true}}})
                    :Frame("ApiDispatchTroopAck",new(){["Code"]=LocalInstanceMaps.CodeOk,["Square"]=TroopSquare(run,t,now),["Dst"]=W(to.X,to.Y)});
                return head.Concat(TroopIndex(run,me.Character,now)).Concat(update).ToArray();
            }
            case MoveStopReq:
            {
                if(!run.Troops.TryGetValue(L(f.GetValueOrDefault("TroopId")),out var t) || t.Character!=me.Character)return Comm(inner.ApiId,LocalInstanceMaps.BadParam);
                if(t.Moving)
                {
                    var at=t.PositionAt(now);(t.ToX,t.ToY)=at;(t.FromX,t.FromY)=at;t.State="stationed";t.TargetBoss=-1;t.TargetId=0;
                    var stop=Frame("ApiMoveStopNtf",new(){["CharId"]=t.Id,["Pos"]=W(at.X,at.Y),["Tick"]=tick});
                    broadcast.Add(stop);
                    return stop.Concat(TroopIndex(run,me.Character,now)).Concat(Comm(inner.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
                }
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
            }
            case RecallReq or TroopStationReq:
            {
                if(!run.Troops.TryGetValue(L(f.GetValueOrDefault("TroopId")),out var t) || t.Character!=me.Character)return Comm(inner.ApiId,LocalInstanceMaps.BadParam);
                // Own rule: the troop walks back beside its castle and is refilled to full strength on arrival ("station and recover").
                var home=Home(me.Index);
                Leg(t,t.PositionAt(now),home,now,"returning",combat);t.TargetBoss=-1;t.TargetId=0;
                log?.Invoke($"Ceroli troop {t.Id} returns to the castle ({(t.EndMs-now)/1000}s)");
                var update=Frame("ApiSquareUpdateNtf",new(){["Square"]=TroopSquare(run,t,now),["Tick"]=tick});
                broadcast.Add(update);
                return update.Concat(TroopIndex(run,me.Character,now)).Concat(Comm(inner.ApiId,LocalInstanceMaps.CodeOk)).ToArray();
            }
            case TdUseSkillReq:return UseSkill(instance,run,me,f,combat,now,log,broadcast);
            case DropRollChoiceReq:
            {
                if(!run.Rolls.TryGetValue((int)L(f.GetValueOrDefault("DropId")),out var roll) || roll.Finish || !roll.Choices.TryGetValue(me.Character,out var c) || c.State!=RollNotChosen)
                    return Comm(inner.ApiId,LocalInstanceMaps.BadParam);
                var confirm=f.GetValueOrDefault("Confirm") is true;
                var point=confirm?Random.Shared.Next(1,101):0;
                roll.Choices[me.Character]=(confirm?RollConfirm:RollAbandon,point);
                roll.Records.Add((me.Character,confirm?RollConfirm:RollAbandon,point));
                log?.Invoke($"Ceroli roll {roll.Id}: {(confirm?"rolled "+point:"passed")}");
                var update=roll.Choices.Values.All(x=>x.State!=RollNotChosen)?FinishRoll(instance,run,roll,log):RollUpdate(roll);
                broadcast.Add(update);
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk).Concat(update).ToArray();
            }
        }
        return null;
    }
    // A troop attacking a boss stops at the boss's edge (own rule: 120 units before the boss position).
    private static (double X,double Y) ApproachPoint((double X,double Y) from,(double X,double Y) boss)
    {
        var d=Dist(from,boss);
        if(d<=ApproachDistance)return from;
        return (boss.X+(from.X-boss.X)*ApproachDistance/d,boss.Y+(from.Y-boss.Y)*ApproachDistance/d);
    }
    private static void Leg(LocalCeroliTroop t,(double X,double Y) from,(double X,double Y) to,long now,string state,LocalCeroliCombatSettings combat)
    {
        (t.FromX,t.FromY)=from;(t.ToX,t.ToY)=to;t.StartMs=now;t.EndMs=now+(long)Math.Ceiling(Dist(from,to)/combat.MarchSpeed*1000);t.State=state;t.Leg++;
    }
    private double EnergyOf(LocalCeroliMember m,long now)=>Math.Min(store.Rules.EnergyMax,m.Energy+Math.Max(0,now-m.EnergyMs)/1000.0*store.Rules.EnergyPerSec);
    private byte[] UseSkill(LocalInstance instance,LocalCeroliRun run,LocalCeroliMember me,IReadOnlyDictionary<string,object?> f,LocalCeroliCombatSettings combat,long now,
        Action<string>? log,List<byte[]> broadcast)
    {
        var id=(int)L(f.GetValueOrDefault("SkillId"));
        var nowS=now/1000;
        if(run.Resolved || !me.Skills.Contains(id) || !store.Rules.Skills.TryGetValue(id,out var skill))return Comm(TdUseSkillReq,LocalInstanceMaps.BadParam);
        if(!run.Troops.Values.Any(t=>t.Character==me.Character && t.Units>0))return Comm(TdUseSkillReq,CodeNoTroop);
        if(me.CdSec.GetValueOrDefault(id)>nowS || me.PublicCdSec>nowS)return Comm(TdUseSkillReq,CodeSkillCd);
        var energy=EnergyOf(me,now);var cost=skill.NeedEnergy*store.Rules.EnergyUnit;
        if(energy<cost)return Comm(TdUseSkillReq,CodeNoEnergy);
        me.Energy=energy-cost;me.EnergyMs=now;me.CdSec[id]=nowS+skill.Cd;me.PublicCdSec=nowS+skill.PublicCd;
        // Own rule: enemy skills hit bosses (single target: the chosen boss; area: every boss within 360 units of the point, or of the
        // own troop without a point) for skillDamage each; friendly skills refill the member's troops.
        var hits=new List<int>();
        if(skill.PlayerTarget==2)
        {
            var target=L(f.GetValueOrDefault("Target"));
            for(var i=0;i<run.Bosses.Length;i++)if(run.Bosses[i].Alive && run.BossId(i+1)==target)hits.Add(i);
            if(hits.Count==0)
            {
                var at=In(f.GetValueOrDefault("Pos"))??run.Troops.Values.First(t=>t.Character==me.Character).PositionAt(now);
                for(var i=0;i<run.Bosses.Length;i++)if(run.Bosses[i].Alive && Dist(at,BossPos(i))<=Math.Max(BossReach,skill.Area))hits.Add(i);
                if(skill.TargetType==2 && hits.Count>1)hits=[hits.OrderBy(i=>Dist(at,BossPos(i))).First()];
            }
        }
        else foreach(var t in run.Troops.Values.Where(t=>t.Character==me.Character))t.Units=t.MaxUnits;
        var tick=LocalInstanceTransport.Tick(instance);
        var output=new List<byte[]>();
        foreach(var i in hits)Damage(instance,run,run.Bosses[i],me,combat.SkillDamage,tick,output,log);
        log?.Invoke($"Ceroli skill {id} used: {(hits.Count>0?"hits boss "+string.Join(",",hits.Select(h=>h+1))+" for "+combat.SkillDamage:skill.PlayerTarget==2?"no boss in range":"troops refilled")}, energy {me.Energy:0}");
        output.Add(Battle(run,0,run.Resolved?BattleSuccess:BattleFight));
        broadcast.AddRange(output);
        var reply=Comm(TdUseSkillReq,LocalInstanceMaps.CodeOk).Concat(BattleSkills(run,me,now)).Concat(output.SelectMany(b=>b)).ToArray();
        if(run.Bosses.All(b=>!b.Alive) && !run.Resolved)ResolveLater(instance,run,log);
        return reply;
    }
    private void Damage(LocalInstance instance,LocalCeroliRun run,LocalCeroliBossState boss,LocalCeroliMember by,long amount,int tick,List<byte[]> output,Action<string>? log)
    {
        if(!boss.Alive || amount<=0)return;
        var dealt=Math.Min(amount,boss.Hp);
        boss.Hp-=dealt;by.Damage+=dealt;
        if(boss.Hp>0){output.Add(Frame("ApiSquareUpdateNtf",new(){["Square"]=BossSquare(run,boss,tick),["Tick"]=tick}));return;}
        boss.Alive=false;boss.KilledBy=by.Character;
        log?.Invoke($"Ceroli boss {boss.Index+1} killed (stage {run.Stage.Id}, last hit character {by.Character})");
        output.Add(Frame("ApiCharDisappearNtf",new(){["CharId"]=run.BossId(boss.Index+1),["Tick"]=tick,["Dead"]=true,["DeadAnima"]=true}));
        foreach(var t in run.Troops.Values.Where(t=>t.TargetBoss==boss.Index))
        {
            t.TargetBoss=-1;t.TargetId=0;
            if(t.State=="fighting"){t.State="stationed";output.Add(Frame("ApiSquareUpdateNtf",new(){["Square"]=TroopSquare(run,t,LocalInstanceMaps.NowMs),["Tick"]=tick}));}
        }
        // Own rule: every fallen boss drops one roll item (Dungeon_const Random_Reward_ID) for the members to roll for.
        if(store.Rules.RollLoot.Length>0 && Combat is { } combat)
        {
            var nowS=NowSec;
            var roll=new LocalCeroliRoll{Id=++run.NextRoll,Loot=store.Rules.RollLoot[(run.NextRoll-1)%store.Rules.RollLoot.Length],StartSec=nowS,ExpireSec=nowS+combat.RollSeconds};
            foreach(var m in run.Members.Values.Where(m=>!m.Left))roll.Choices[m.Character]=(RollNotChosen,0);
            run.Rolls[roll.Id]=roll;
            output.Add(RollUpdate(roll));
            log?.Invoke($"Ceroli roll {roll.Id} opened: item {roll.Loot.SubType} x{roll.Loot.Value}, {combat.RollSeconds}s");
        }
    }
    private byte[] RollUpdate(LocalCeroliRoll roll)
    {
        string Name(long c)=>store.Player?.Invoke(c).Name??"";
        object Choice(long c,int state,int point)=>new Dictionary<string,object?>{["PlayerId"]=LocalInstanceMaps.PlayerId(c),["State"]=state,["Point"]=point,["Name"]=Name(c)};
        var e=new Dictionary<string,object?>
        {
            ["Id"]=roll.Id,["Loot"]=new Dictionary<string,object?>{["Type"]=roll.Loot.Type,["SubType"]=roll.Loot.SubType,["Value"]=roll.Loot.Value},
            ["Choices"]=roll.Choices.Select(c=>Choice(c.Key,c.Value.State,c.Value.Point)).ToArray(),
            ["Records"]=roll.Records.Select(r=>Choice(r.Character,r.State,r.Point)).ToArray(),
            ["ExpireTime"]=roll.ExpireSec,["StartTime"]=roll.StartSec,["Finish"]=roll.Finish
        };
        if(roll.Finish)e["ResultPlayer"]=roll.Winner>0?LocalInstanceMaps.PlayerId(roll.Winner):0L;
        return Frame("ApiDropRollUpdateNtf",new(){["Elements"]=new object[]{e}});
    }
    // Highest point among the members who rolled wins; the item comes as a mail with attachment (TdKillNpc). Returns the final update.
    private byte[] FinishRoll(LocalInstance instance,LocalCeroliRun run,LocalCeroliRoll roll,Action<string>? log)
    {
        foreach(var c in roll.Choices.Where(c=>c.Value.State==RollNotChosen).ToArray())roll.Choices[c.Key]=(RollAbandon,0);
        var best=roll.Choices.Where(c=>c.Value.State==RollConfirm).OrderByDescending(c=>c.Value.Point).ThenBy(c=>c.Key).Select(c=>c.Key).FirstOrDefault();
        roll.Finish=true;roll.Winner=best;
        foreach(var c in roll.Choices.Where(c=>c.Value.State==RollConfirm).ToArray())roll.Choices[c.Key]=(c.Key==best?RollGot:RollNoResult,c.Value.Point);
        if(best>0)
        {
            roll.Records.Add((best,RollGot,roll.Choices[best].Point));
            store.SendMail(best,$"ceroli-roll:{instance.Session}:{roll.Id}",[roll.Loot]);
        }
        log?.Invoke($"Ceroli roll {roll.Id} finished: {(best>0?"won by character "+best+" ("+roll.Choices[best].Point+")":"nobody rolled")}");
        return RollUpdate(roll);
    }
    // 3855 TdBattleSkillsNtf: the member's equipped skills (slot 1 main, 2 sub, 3 common), absolute cooldown ends, energy.
    private byte[] BattleSkills(LocalCeroliRun run,LocalCeroliMember m,long now)=>Frame("ApiTdBattleSkillsNtf",new()
    {
        ["Skills"]=m.Skills.Where(store.Rules.Skills.ContainsKey).Select(id=>
        {
            var k=store.Rules.Skills[id];
            return (object)new Dictionary<string,object?>{["SkillId"]=id,["Type"]=k.Type,["Slot"]=k.Type%10 is 1?1:k.Type==99?3:2,["Cd"]=(int)Math.Min(int.MaxValue,m.CdSec.GetValueOrDefault(id)),
                ["ConfigCd"]=k.Cd,["ConfigCost"]=k.NeedEnergy,["ConfigLv"]=1};
        }).ToArray(),
        ["Energy"]=(int)EnergyOf(m,now),["PublicCd"]=(int)Math.Min(int.MaxValue,m.PublicCdSec),["Job"]=m.Job
    });

    // v1 timing: fight push after 2 s, result after resultDelaySeconds.
    private void ScheduleResult(LocalInstance instance,LocalCeroliRun run,Action<string>? log)
    {
        LocalInstanceTimers.After(instance,TimeSpan.FromSeconds(2),async()=>
        {
            List<(long,byte[])> sends;
            lock(instance.Gate)
            {
                if(run.Resolved)return;
                sends=OnMap(instance,run).Select(m=>(m,transport.Wrap(instance.Session,TroopIndex(run,m,LocalInstanceMaps.NowMs).Concat(Battle(run,m,BattleFight)).ToArray()))).ToList();
            }
            foreach(var (m,b) in sends)await LocalInstanceTimers.Send(m,b);
        },e=>log?.Invoke("Ceroli fight push failed: "+e));
        LocalInstanceTimers.After(instance,TimeSpan.FromSeconds(S.ResultDelaySeconds),async()=>
        {
            List<(long,byte[])> sends;
            lock(instance.Gate)
            {
                if(run.Resolved || instances.Get(instance.Session) is null)return;
                sends=Resolve(instance,run,true,log);
            }
            foreach(var (m,b) in sends)await LocalInstanceTimers.Send(m,b);
        },e=>log?.Invoke("Ceroli result push failed: "+e));
    }
    // Combat loop: one tick per second (marches arrive, fighting troops hurt their boss); fight pushes every 3 s while anything
    // happens; the result when all bosses fell or at resultDelaySeconds (timeoutResult).
    private void ScheduleCombat(LocalInstance instance,LocalCeroliRun run,Action<string>? log)
    {
        var combat=Combat!;var ticks=0;
        async Task Step()
        {
            List<(long,byte[])> sends=[];
            lock(instance.Gate)
            {
                if(run.Resolved || instances.Get(instance.Session) is null)return;
                var now=LocalInstanceMaps.NowMs;var tick=LocalInstanceTransport.Tick(instance);
                var output=new List<byte[]>();var changed=false;
                if(++ticks==2){output.Add(Battle(run,0,BattleFight));}
                foreach(var t in run.Troops.Values)
                {
                    if(t.Moving && now>=t.EndMs)
                    {
                        changed=true;
                        if(t.State=="returning"){t.State="stationed";t.Units=t.MaxUnits;}
                        else t.State=t.TargetBoss>=0 && run.Bosses[t.TargetBoss].Alive?"fighting":"stationed";
                        (t.FromX,t.FromY)=(t.ToX,t.ToY);
                        output.Add(Frame("ApiSquareUpdateNtf",new(){["Square"]=TroopSquare(run,t,now),["Tick"]=tick}));
                        log?.Invoke($"Ceroli march {t.Id} arrived: {t.State}{(t.State=="fighting"?" boss "+(t.TargetBoss+1):"")}");
                    }
                }
                foreach(var t in run.Troops.Values.Where(t=>t.State=="fighting" && t.TargetBoss>=0).ToArray())
                {
                    // Re-check: a kill earlier in this loop releases every troop on that boss (TargetBoss -1). Client test
                    // inst200-014 (two members on one boss): run.Bosses[-1] -> IndexOutOfRangeException, combat loop stopped.
                    if(t.State!="fighting" || t.TargetBoss<0)continue;
                    var boss=run.Bosses[t.TargetBoss];
                    if(!boss.Alive){t.State="stationed";t.TargetBoss=-1;continue;}
                    changed=true;
                    Damage(instance,run,boss,run.Members[t.Character],combat.TroopDps*t.Units/Math.Max(1,t.MaxUnits),tick,output,log);
                }
                foreach(var roll in run.Rolls.Values.Where(r=>!r.Finish && NowSec>=r.ExpireSec).ToArray())output.Add(FinishRoll(instance,run,roll,log));
                if(changed && !run.Resolved)output.Add(Battle(run,0,BattleFight));
                if(output.Count>0)
                {
                    var bytes=transport.Wrap(instance.Session,output.SelectMany(b=>b).ToArray());
                    foreach(var m in OnMap(instance,run))sends.Add((m,bytes));
                }
                var timeout=now>=run.StartMs+S.ResultDelaySeconds*1000L;
                if(run.Bosses.All(b=>!b.Alive) || timeout)
                {
                    if(timeout && run.Bosses.Any(b=>b.Alive))log?.Invoke($"Ceroli time limit reached: {run.Bosses.Count(b=>b.Alive)} boss(es) alive, result {(combat.TimeoutSuccess?"success":"fail")}");
                    sends.AddRange(Resolve(instance,run,!timeout || combat.TimeoutSuccess,log));
                }
            }
            foreach(var (m,b) in sends)await LocalInstanceTimers.Send(m,b);
            if(!run.Resolved)Next();
        }
        // A failing tick logs the full exception (with stack) and the loop goes on (at most 5 failures in a row would stop it).
        var failures=0;
        void Next()=>LocalInstanceTimers.After(instance,TimeSpan.FromSeconds(1),async()=>{await Step();failures=0;},e=>
        {
            log?.Invoke("Ceroli combat tick failed: "+e);
            if(!run.Resolved && ++failures<5)Next();
        });
        Next();
    }
    private void ResolveLater(LocalInstance instance,LocalCeroliRun run,Action<string>? log)=>LocalInstanceTimers.After(instance,TimeSpan.FromMilliseconds(500),async()=>
    {
        List<(long,byte[])> sends;
        lock(instance.Gate){if(run.Resolved)return;sends=Resolve(instance,run,true,log);}
        foreach(var (m,b) in sends)await LocalInstanceTimers.Send(m,b);
    },e=>log?.Invoke("Ceroli result push failed: "+e));
    // Result for every member still in the run: success books the stage (RecordWin), the loot and one reward mail per member.
    private List<(long,byte[])> Resolve(LocalInstance instance,LocalCeroliRun run,bool success,Action<string>? log)
    {
        run.Resolved=true;instance.State=success?LocalInstanceMaps.StateSuccess:LocalInstanceMaps.StateFail;
        if(!success)instance.FailReason=LocalInstanceMaps.FailTimeout;
        var tick=LocalInstanceTransport.Tick(instance);
        var disappear=new List<byte[]>();
        if(success)
        {
            foreach(var b in run.Bosses.Where(b=>b.Alive)){b.Alive=false;disappear.Add(Frame("ApiCharDisappearNtf",new(){["CharId"]=run.BossId(b.Index+1),["Tick"]=tick,["Dead"]=true,["DeadAnima"]=true}));}
            foreach(var m in run.Members.Values.Where(m=>!m.Left))
            {
                m.Rewarded=store.RecordWin(m.Character,run.Stage.Id);
                m.Loot=m.Rewarded?store.RunLoot(run.Stage.Id):[];
                if(m.Rewarded)store.SendMail(m.Character,run.Members.Count==1?"ceroli:"+instance.Session:$"ceroli:{instance.Session}:{m.Character}",m.Loot);
                log?.Invoke($"Ceroli result pushed: stage {run.Stage.Id} success, rewarded {m.Rewarded}{(run.Members.Count>1?$" (character {m.Character}, damage {m.Damage})":"")}");
            }
            run.Loot=run.Members.Values.FirstOrDefault()?.Loot??[];
        }
        else log?.Invoke($"Ceroli result pushed: stage {run.Stage.Id} fail");
        // The player's troop stays on the map (MapUIDungeonHUD.RefreshRightBarsVisible shows LC_RAID_BATTLE_NOTICE2 "your troops
        // were defeated ... resend from an activated camp" while TeamDungeonHandler.GetMyTroops is empty; client test cer-004).
        return OnMap(instance,run).Select(m=>(m,transport.Wrap(instance.Session,disappear.SelectMany(d=>d).Concat(TroopIndex(run,m,LocalInstanceMaps.NowMs))
            .Concat(Battle(run,m,success?BattleSuccess:BattleFail)).ToArray()))).ToList();
    }

    // 3803 TdBattleUpdateNtf (TeamDungeonHandler.BuildBattleInfo): MemberRewards opens the victory page. character 0 = the shared view.
    public byte[] Battle(LocalCeroliRun run,long character,int state)
    {
        var total=Math.Max(1,run.Members.Values.Sum(m=>m.Damage));
        var leader=run.Members.Values.OrderByDescending(m=>m.Damage).ThenBy(m=>m.Index).First();
        var f=new Dictionary<string,object?>
        {
            ["State"]=state,["EndTime"]=run.StartMs>0?run.StartMs+run.Stage.GameTime*1000L:LocalInstanceMaps.NowMs+run.Stage.GameTime*1000L,["TotalTime"]=(long)run.Stage.GameTime,
            ["Bosses"]=run.Stage.Bosses.Select((b,i)=>(object)new Dictionary<string,object?>{["BossId"]=b.HeroId,["State"]=state==BattleSuccess || !run.Bosses[i].Alive?BossKilled:BossSpawned}).ToArray(),
            ["Members"]=run.Members.Values.OrderBy(m=>m.Index).Select(m=>
            {
                var (name,abbr,power)=store.Player?.Invoke(m.Character)??("","",0L);
                var troops=run.Troops.Values.Where(t=>t.Character==m.Character).ToList();
                var own=run.TroopOf(m.Index);
                var units=troops.Sum(t=>t.Units);var max=troops.Sum(t=>t.MaxUnits);
                return (object)new Dictionary<string,object?>
                {
                    ["ID"]=LocalInstanceMaps.PlayerId(m.Character),["Name"]=name,["AllianceAbbr"]=abbr,["Power"]=power,
                    ["UnitsCnt"]=troops.Count>0?units:1000L,["MaxUnitsCnt"]=troops.Count>0?max:1000L,
                    ["Damage"]=state==BattleSuccess && run.Members.Count==1 && m.Damage==0?1_000_000L:m.Damage,["Entered"]=m.Entered || run.Members.Count==1,["Destroyed"]=false,
                    ["Dispatched"]=troops.Any(t=>t.State!="stationed"),["TroopId"]=own,["CharId"]=own,["Job"]=m.Job,
                    ["Stationed"]=troops.All(t=>t.State=="stationed")
                };
            }).ToArray()
        };
        if(state==BattleSuccess)
        {
            f["DestroyTime"]=Sec(LocalInstanceMaps.NowMs)+S.DestroySeconds;
            // TeamDungeon_Victory.InitStaticUI sets txt_Info to LC_RAID_REWARD_OPEN_DETAIL ("<name> opened a chest") only when
            // battleInfo.openPlayer is set: the member with the most damage (solo: the player).
            f["OpenPlayer"]=store.Player?.Invoke(leader.Character).Name??"";
            f["MemberRewards"]=run.Members.Values.OrderByDescending(m=>m.Damage).ThenBy(m=>m.Index).Select((m,i)=>
            {
                var (name,abbr,_)=store.Player?.Invoke(m.Character)??("","",0L);
                return (object)new Dictionary<string,object?>
                {
                    ["PlayerId"]=LocalInstanceMaps.PlayerId(m.Character),["Name"]=name,["Avatar"]=LocalAvatar.Of(m.Character,"1"),
                    ["DamageRate"]=run.Members.Count==1?1f:(float)(m.Damage/(double)total),["Order"]=i+1,["Abbr"]=abbr,
                    ["Loots"]=m.Loot.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()
                };
            }).ToArray();
        }
        return Frame("ApiTdBattleUpdateNtf",f);
    }

    private Dictionary<string,object?> Info(long character,LocalInstance? dungeon,bool withUseEvent)
    {
        var states=store.States(character);
        var f=new Dictionary<string,object?>
        {
            ["Code"]=LocalInstanceMaps.CodeOk,["Open"]=true,
            ["Stages"]=states.Select(s=>(object)new Dictionary<string,object?>
            {
                ["CfgId"]=s.CfgId,["State"]=s.Finished?3:2,["Open"]=true,["RefreshTime"]=Sec(s.PeriodEndMs),
                ["BossRewardCnt"]=Enumerable.Repeat((object)s.Rewarded,3).ToArray(),["SavePoint"]=1,
                ["Skills"]=S.ThemeSkills.Select((k,i)=>(object)new Dictionary<string,object?>{["Id"]=i+1,["SkillId"]=k.SkillId,["Level"]=k.Level,["SkillTrans"]=Array.Empty<object>()}).ToArray()
            }).ToArray()
        };
        if(withUseEvent)f["UseEvent"]=true;
        if(dungeon is not null)f["Dungeon"]=transport.DungeonInfo(dungeon,dungeon.EndMs);
        return f;
    }

    private Dictionary<string,object?> TeamInfo(LocalCeroliTeam t)
    {
        var r=new Dictionary<string,object?>
        {
            ["ID"]=t.Id,["OriTargetIds"]=new object[]{t.Cfg},["Random"]=t.Random,["Leader"]=LocalInstanceMaps.PlayerId(t.Leader),["TargetId"]=t.Cfg,
            ["MaxMemberCnt"]=store.Rules.Stages[t.Cfg].MemberCnt,["InviteTime"]=t.InviteTimeSec,["SavePoint"]=1,
            ["Members"]=t.Members.Select((c,i)=>
            {
                var (name,abbr,power)=store.Player?.Invoke(c)??("","",0L);
                var states=store.States(c).ToDictionary(s=>s.CfgId);
                var (job,skills)=Loadout(c);
                var m=new Dictionary<string,object?>
                {
                    ["ID"]=LocalInstanceMaps.PlayerId(c),["Name"]=name,["AllianceAbbr"]=abbr,["Power"]=power,["TargetIds"]=new object[]{t.Cfg},["Index"]=i+1,
                    ["OriServerId"]=1,["Avatar"]=LocalAvatar.Of(c,"1"),["RandomMatch"]=t.Random,
                    ["BossRewardCnt"]=Enumerable.Repeat((object)(states.TryGetValue(t.Cfg,out var st)?st.Rewarded:0),3).ToArray(),["Job"]=job
                };
                if(store.Rules.Skills.Count>0)m["SkillIds"]=skills.Cast<object>().ToArray();
                if(t.Match==MatchMatching)m["MatchStartTime"]=Sec(t.MatchStartMs);
                return (object)m;
            }).ToArray()
        };
        // TeamDungeonHandler.GetMemberState / TeamManage.SetBtnShow: a present MatchInfo with TdStop gives no member state (empty own row)
        // and no button; the plain own row and the Invite/Match buttons need matchInfo == nil, so it is omitted while no match runs.
        if(t.Match!=MatchStop)r["MatchInfo"]=MatchInfo(t);
        return r;
    }
    // Choices hold only members who answered (BuildMemberChoices: choices[PlayerId].isReady = Confirm). An own entry with Confirm=false
    // means "refused" (MEMBERSTATE_LEAVE; 3832 then drops the team), so WaitReady carries no entry until the member's Ready click.
    private static Dictionary<string,object?> MatchInfo(LocalCeroliTeam t)=>new()
    {
        ["State"]=t.Match,
        ["Choices"]=t.Match is MatchWaitReady or MatchReady
            ?t.Members.Where(m=>t.Choices.GetValueOrDefault(m) || t.Match==MatchReady).Select(m=>(object)new Dictionary<string,object?>{["PlayerId"]=LocalInstanceMaps.PlayerId(m),["Confirm"]=true}).ToArray()
            :Array.Empty<object>()
    };

    private Dictionary<string,object?> Castle(LocalCeroliRun run,LocalCeroliMember m)
    {
        var (name,_,power)=store.Player?.Invoke(m.Character)??("","",0L);
        var me=LocalInstanceMaps.PlayerId(m.Character);var (bx,by)=Born(m.Index);
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=run.CastleOf(m.Index),["Type"]=3,["Pos"]=W(bx,by),["Radius"]=1f,
                ["Dir"]=LocalInstanceTransport.Pos(0,1),["AllianceId"]=0L,["CountryId"]=1},
            ["PlayerId"]=me,["Name"]=name,["TownCenterLevel"]=25,["CityWallLevel"]=1,["Power"]=power,["Civilization"]=1,
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=me,["PlayerName"]=name,["TroopId"]=0L,["AppUid"]="",["SkillSystem"]=new Dictionary<string,object?>()},
            ["GuardTower"]=new Dictionary<string,object?>{["HP"]=1000,["HPSpeed"]=0,["Interval"]=1L,["NextUpdateTime"]=0L,["Level"]=1,["TickHP"]=1000},
            ["Troop"]=new Dictionary<string,object?>{["TroopId"]=0L,["PlayerId"]=me,["PlayerName"]=name,["Heros"]=Array.Empty<object>(),
                ["Units"]=Array.Empty<object>(),["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L},
            ["Durability"]=1000d,["MaxDurability"]=1000d,["HP"]=new Dictionary<string,object?>{["HP"]=1000L,["MaxHP"]=1000L}
        };
    }
    // Another member's city on the map: ApiCastleUpdateNtf {Castle = MapCastle with GuardTower, Troop, Captain ...} (own rule: the original
    // shape of team cities is not recorded; the kingdom map announces foreign cities the same way).
    private byte[] CastleUpdate(LocalCeroliRun run,LocalCeroliMember m,int tick)=>Frame("ApiCastleUpdateNtf",new(){["Castle"]=Castle(run,m),["Tick"]=tick});
    // The player's own troop on the map (own rule, local-ceroli-v1 rule 2): one stationed march beside the castle with the player's
    // first commander and 1000 units. Client contract: MapUIDungeonHUD.RefreshRightBarsVisible (proto 37) shows the centre tip
    // LC_RAID_BATTLE_NOTICE / LC_RAID_BATTLE_NOTICE2 ("Your troops were defeated. You can resend them from an activated camp.")
    // while Utils.TableLen(TeamDungeonHandler.GetMyTroops()) <= 0; GetMyTroops = DungeonHandler.GetSessionData(session).AllTroops,
    // filled by a session 1005 PlayerTroopIndexNtf (DungeonHandler.HandlePlayerTroopIndexNtf). With a troop it shows the right
    // bars and clears the tip. Client test cer-004: without it the tip stayed under the victory page.
    private int FirstHero()
    {
        try
        {
            if(Heroes?.Invoke() is { } list)
                foreach(var h in list)
                    if(h.GetValueOrDefault("HeroId") is int id && id>0)return id;
        }
        catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or Npgsql.NpgsqlException){}
        return 0;
    }
    private Dictionary<string,object?> TroopInfo(LocalCeroliTroop t,string name)
    {
        var heroes=t.Hero>0?new object[]{new Dictionary<string,object?>{["HeroId"]=t.Hero,["Label"]=1,["Level"]=1,["Star"]=1,["Awaked"]=false}}:Array.Empty<object>();
        return new()
        {
            ["TroopId"]=t.Id,["PlayerId"]=LocalInstanceMaps.PlayerId(t.Character),["PlayerName"]=name,["Heros"]=heroes,["HeroLevel"]=1,
            ["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
            ["Units"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=t.Units,["MaxCount"]=t.MaxUnits}},
            ["SUnits"]=new object[]{new Dictionary<string,object?>{["UnitId"]=1,["Count"]=(int)Math.Min(int.MaxValue,t.Units),["MaxCount"]=(int)Math.Min(int.MaxValue,t.MaxUnits)}},["Tag"]=""
        };
    }
    private Dictionary<string,object?> TroopSquare(LocalCeroliRun run,LocalCeroliTroop t,long now)
    {
        var (name,_,_)=store.Player?.Invoke(t.Character)??("","",0L);
        var me=LocalInstanceMaps.PlayerId(t.Character);
        var member=run.Members[t.Character];var (cx,cy)=Born(member.Index);
        var troop=TroopInfo(t,name);
        var at=t.Moving?(t.FromX,t.FromY):(t.ToX,t.ToY);
        var (dx,dy)=(t.ToX-t.FromX,t.ToY-t.FromY);var len=Math.Sqrt(dx*dx+dy*dy);
        var square=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=t.Id,["Type"]=1,["Pos"]=W(at.Item1,at.Item2),["Radius"]=1f,
                ["Dir"]=len>0.001?LocalInstanceTransport.Pos(dx/len,dy/len):LocalInstanceTransport.Pos(1,0),["AllianceId"]=0L},
            ["PlayerId"]=me,["Name"]=name,["State"]=t.Moving?2:3,["IsFighting"]=t.State=="fighting",
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=me,["PlayerName"]=name,["TroopId"]=t.Id,
                ["Heros"]=((object[])troop["Heros"]!).Select(h=>(object)new Dictionary<string,object?>((Dictionary<string,object?>)h){["Skills"]=Array.Empty<object>()}).ToArray(),
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{troop},["CaptainCastlePos"]=W(cx,cy)
        };
        if(t.State=="fighting")square["TargetId"]=t.TargetId;
        if(t.Moving && Combat is { } combat)
        {
            var start=W(t.FromX,t.FromY);var end=W(t.ToX,t.ToY);
            square["Move"]=new Dictionary<string,object?>
            {
                ["MoveId"]=(t.Id%1_000_000)*1000+t.Leg%1000,["Pos"]=start,["Path"]=new object[]{start,end},["Speed"]=(float)combat.MarchSpeed,
                ["PosTs"]=t.StartMs,["PathIdx"]=0,["StartTs"]=t.StartMs,
                ["Target"]=new Dictionary<string,object?>{["CharId"]=t.TargetId,["PlayerId"]=t.TargetId>0?(long)LocalCombatRules.NpcPlayer:0L,["AllianceId"]=0L}
            };
        }
        return square;
    }
    // 1005 PlayerTroopIndexNtf (session): the member's troops (same shape as the Ark battlefield marches, client-verified there: arkbf2-007).
    public byte[] TroopIndex(LocalCeroliRun run,long character,long now)
    {
        var (name,_,_)=store.Player?.Invoke(character)??("","",0L);
        var list=run.Troops.Values.Where(t=>t.Character==character).OrderBy(t=>t.Id).Select(t=>
        {
            var pos=t.PositionAt(now);
            var index=new Dictionary<string,object?>
            {
                ["TroopId"]=t.Id,["Action"]=1,["Troop"]=TroopInfo(t,name),["State"]=t.Moving?2:4,["Pos"]=W(pos.X,pos.Y),
                ["StartTime"]=t.Moving?t.StartMs:now,["EndTime"]=t.Moving?t.EndMs:now,["CharId"]=t.Id,["CharType"]=1,["Load"]=0d,["Collected"]=0d,["CollectStartTime"]=0L,["CollectSpeed"]=0d
            };
            // Carrier always (like the Ark battlefield): WorldMapHandler proto 227 (_BuildTroopIndex, line 6265) reads carrier.charId
            // without a nil check; client test inst200-013 crashed on the first march (moving index had no Carrier).
            index["Carrier"]=new Dictionary<string,object?>{["CharId"]=t.Id,["Pos"]=W(pos.X,pos.Y),["CharType"]=1};
            return (object)index;
        }).ToArray();
        return list.Length==0?[]:Frame("ApiPlayerTroopIndexNtf",new(){["List"]=list});
    }
    // Boss square: NPC player -2 with the boss's barbarian row (barbarian_Barbarian Type 39 NpcTeamDungeon) and commander; the unit
    // count shows the remaining boss health (own rule: 60 000 units at full health).
    private Dictionary<string,object?> BossSquare(LocalCeroliRun run,LocalCeroliBossState state,int tick)
    {
        var b=run.Stage.Bosses[state.Index];var index=state.Index+1;
        var id=run.BossId(index);var p=S.Bosses[state.Index];
        // Unit counts show the remaining boss health (own rule): original troop rows scaled by Hp/MaxHp.
        var units=b.SquareUnits.Select(u=>(u.UnitId,Count:Math.Max(1L,u.Count*state.Hp/Math.Max(1,state.MaxHp)),Max:u.Count)).ToArray();
        var hero=new Dictionary<string,object?>{["HeroId"]=b.SquareHeroId,["Level"]=b.SquareLevel,["Star"]=b.SquareStar,["Label"]=1,["Awaked"]=false,["Skills"]=Array.Empty<object>()};
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=id,["Type"]=1,["Pos"]=W(p.X,p.Y),["Radius"]=1f,["Dir"]=LocalInstanceTransport.Pos(-1,-0.5),["AllianceId"]=0L},
            ["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["Name"]="",["State"]=1,["IsFighting"]=run.Troops.Values.Any(t=>t.State=="fighting" && t.TargetBoss==state.Index),["TownCenterLevel"]=0,
            ["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=b.BarbarianId,["DisappearTick"]=tick+86_400,["BType"]=39},
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",["TroopId"]=id,["Heros"]=new object[]{hero},
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{new Dictionary<string,object?>
            {
                ["TroopId"]=id,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=b.SquareHeroId,["Label"]=1,["Level"]=b.SquareLevel,["Star"]=b.SquareStar,["Awaked"]=false}},
                ["HeroLevel"]=b.SquareLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                ["Units"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=u.Count,["MaxCount"]=u.Max}).ToArray(),
                ["SUnits"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.UnitId,["Count"]=(int)Math.Min(int.MaxValue,u.Count),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Max)}).ToArray()
            }}
        };
    }    public static object[] HeroModeSkills(LocalCeroliLegendSettings legend)=>legend.HeroModeSkills.Select((s,i)=>(object)new Dictionary<string,object?>
        {["Id"]=i+1,["SkillId"]=s.SkillId,["Level"]=s.Level,["SkillTrans"]=Array.Empty<object>()}).ToArray();
}
