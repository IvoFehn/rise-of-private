using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// feature/garrison (docs/local-rules/garrison.md): garrison rules on top of local-pvp-v1.
// - A garrison (reinforcing march, or one still on its way) whose owner is no longer in the city owner's
//   alliance returns home (pvp.reinforce.followsAlliance, own rule).
// - Explicit test aid pvp.reinforce.testRaid (off by default, never a game rule): when a reinforcement arrives in a
//   city, a barbarian raid (troops of fort level `level`, barbarian_Barbarian Type 2) attacks that city `delayMs`
//   later. It is an ordinary city battle (local_pvp_battles kind 'castle') without attacker march: city troops and
//   every garrison defend, losses and reports as for a player attack. It lets a two-client test check the garrison
//   defence without a third player.
public sealed partial class LocalMarchService
{
    public const string GarrisonSchemaSql="""
        ALTER TABLE local_pvp_battles ALTER COLUMN attacker_character DROP NOT NULL;
        ALTER TABLE local_pvp_battles ALTER COLUMN attacker_march DROP NOT NULL;
        ALTER TABLE local_pvp_battles ADD COLUMN IF NOT EXISTS raid_level integer;
        CREATE INDEX IF NOT EXISTS local_pvp_battles_raid_due ON local_pvp_battles(next_tick_ms) WHERE state='marching' AND attacker_march IS NULL;
        """;

    // City battle defenders: every troop at home (taken from the stock for the battle) plus every garrison.
    private List<LocalPvpSide> CastleDefenders(NpgsqlConnection db,NpgsqlTransaction tx,long owner,WorldObject castle)
    {
        var defenders=new List<LocalPvpSide>();
        var account=(long)Scalar(db,tx,"SELECT account_id FROM characters WHERE id=$1",owner)!;
        var name=(string)Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",owner)!;
        var stock=Stock(db,tx,owner);
        foreach(var (u,c) in stock.ToArray())if(!TakeStock(db,tx,owner,u,c))stock.Remove(u);
        var (hero,heroLevel)=CityCommander(db,tx,owner);
        defenders.Add(new LocalPvpSide{Kind="city",Character=owner,Account=account,Name=name,HeroId=hero,HeroLevel=heroLevel,HomeX=castle.X,HomeY=castle.Y,
            Start=new(stock),Units=new(stock)});
        ApplyWallCommanders(db,tx,owner,defenders[0]); // local-wall-commander-v1 (LocalWallCommander.cs)
        foreach(var g in Marches(db,tx,"m.target_id=$1 AND m.state='reinforcing' ORDER BY m.id FOR UPDATE OF m",castle.CharId))defenders.Add(MarchSide(g));
        return defenders;
    }

    // 1181 PlayerCastleReq {PlayerId}: the castle CharId of a player (player and castle share 1_000_000 + character id).
    public long? PlayerCastle(long playerId)
    {
        if(playerId<=0 || WorldCharIds.KindOf(playerId)!=WorldObjectKind.Castle)return null;
        var character=WorldCharIds.CharacterOfCastle(playerId);
        if(Read(db=>Scalar(db,null,"SELECT id FROM characters WHERE id=$1",character)) is not long)return null;
        return World.EnsureCastle(character).CharId;
    }

    // ---------------------------------------------------------------- garrison follows the alliance
    public int AdvanceGarrisons()
    {
        if(Pvp is null || !P.Settings.GarrisonFollowsAlliance)return 0;
        var now=NowMs;
        var foreign=Read(db=>Marches(db,null,"(m.state='reinforcing' OR (m.state='moving' AND m.purpose='reinforce')) ORDER BY m.id LIMIT 200")
            .Where(m=>WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle && !SameAlliance(db,null,m.Character,WorldCharIds.CharacterOfCastle(m.TargetId)))
            .Select(m=>m.Id).ToArray());
        var n=0;
        foreach(var id in foreign)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",id).SingleOrDefault();
                var owner=m is null?0:WorldCharIds.CharacterOfCastle(m.TargetId);
                if(m is null || !(m.State=="reinforcing" || m is {State:"moving",Purpose:"reinforce"}) || SameAlliance(db,tx,m.Character,owner) ||
                   CastleBattle(db,tx,owner) is not null){tx.Rollback();return 0;}
                var p=m.State=="moving"?Clamp(m.PositionAt(now)):(m.ToX,m.ToY);
                GoHome(db,tx,m with{Purpose="station"},p.Item1,p.Item2,now,"reinforce-alliance-left");
                Audit(db,tx,m.Character,"local_pvp_reinforce_left",$"march:{m.Id},castle:{m.TargetId}",now);
                tx.Commit();return 1;
            });
        return n;
    }

    // ---------------------------------------------------------------- test raid (explicit test aid)
    private void ScheduleTestRaid(NpgsqlConnection db,NpgsqlTransaction tx,long owner,WorldObject castle,long at,long now)
    {
        if(Pvp is null || !P.Settings.TestRaidEnabled || !P.Forts.ContainsKey(P.Settings.TestRaidLevel))return;
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_battles WHERE kind='castle' AND attacker_march IS NULL AND target_id=$1 AND state IN ('marching','fighting'))",castle.CharId) is true)return;
        Exec(db,tx,"""
            INSERT INTO local_pvp_battles(kind,attacker_character,attacker_march,target_id,defender_character,state,next_tick_ms,target_x,target_y,raid_level,rule_revision,rule_json,created_ms,updated_ms)
            VALUES('castle',NULL,NULL,$1,$2,'marching',$3,$4,$5,$6,$7,$8::jsonb,$9,$9)
            """,castle.CharId,owner,checked(at+P.Settings.TestRaidDelayMs),castle.X,castle.Y,P.Settings.TestRaidLevel,P.Revision,
            JsonSerializer.Serialize(new{testRaid=true,level=P.Settings.TestRaidLevel,delayMs=P.Settings.TestRaidDelayMs}),now);
        Audit(db,tx,owner,"local_pvp_test_raid_scheduled",$"castle:{castle.CharId},at:{at+P.Settings.TestRaidDelayMs},level:{P.Settings.TestRaidLevel}",now);
    }
    public int AdvanceTestRaids()
    {
        if(Pvp is null)return 0;
        var now=NowMs;
        var due=Read(db=>
        {
            using var c=Cmd(db,null,"SELECT id FROM local_pvp_battles WHERE state='marching' AND attacker_march IS NULL AND next_tick_ms<=$1 ORDER BY id LIMIT 20",now);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        var n=0;
        foreach(var id in due)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();
                PvpGate(db,tx);
                var battle=PvpBattles(db,tx,"id=$1 AND state='marching' AND attacker_march IS NULL FOR UPDATE",id).SingleOrDefault();
                if(battle is null){tx.Rollback();return 0;}
                StartTestRaid(db,tx,battle,NowMs);
                tx.Commit();return 1;
            });
        return n;
    }
    private void StartTestRaid(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle battle,long now)
    {
        var at=battle.NextTickMs;var owner=battle.DefenderCharacter;
        var level=Scalar(db,tx,"SELECT raid_level FROM local_pvp_battles WHERE id=$1",battle.Id) as int? ?? 1;
        var castle=WorldObjectRegistry.Get(db,tx,battle.TargetId);
        var row=P.Forts.GetValueOrDefault(level);
        // Own rule: no raid on a vanished city, a shielded city or a city already fighting.
        if(castle is null || row is null || ShieldEnd(db,tx,owner)>at || CastleBattle(db,tx,owner) is not null){CancelPvp(db,tx,battle.Id,now);return;}
        Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",owner);
        foreach(var g in Marches(db,tx,"m.target_id=$1 AND m.state='reinforcing' ORDER BY m.character_id",battle.TargetId).Select(m=>m.Character).Distinct())
            Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",g);
        var units=row.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        var raider=new LocalPvpSide{Kind="npc",Npc=0,Row=row.Id,HeroId=row.HeroId,HeroLevel=row.HeroLevel,HeroStar=row.HeroStar,
            HomeX=castle.X,HomeY=castle.Y,Start=new(units),Units=new(units)};
        var defenders=CastleDefenders(db,tx,owner,castle);
        ApplyWarfever(db,tx,defenders,at);
        var startTick=Math.Max(0,World.Tick-(int)Math.Min(int.MaxValue,(now-at)/NativeWorldClock.IntervalMs));
        Exec(db,tx,"""
            UPDATE local_pvp_battles SET state='fighting',start_ms=$2,start_tick=$3,next_tick_ms=$4,pos_x=$5,pos_y=$6,atk=$7::jsonb,def=$8::jsonb,updated_ms=$9
            WHERE id=$1 AND state='marching'
            """,battle.Id,at,startTick,checked(at+C.Settings.TickMs),castle.X,castle.Y,SidesJson([raider]),SidesJson(defenders),now);
        foreach(var c in defenders.Select(d=>d.Character).Distinct())RawEvent(db,tx,c,0,"pvp-start:"+Key(battle.Id),now);
        RawEvent(db,tx,owner,0,"under-attack",now);
        TouchCastle(db,tx,owner);
        Audit(db,tx,owner,"local_pvp_test_raid",$"battle:{battle.Id},level:{level},raid:{units.Values.Sum()},def:{defenders.Sum(d=>d.Total)}",now);
        if(defenders.Sum(d=>d.Total)<=0)EndPvpBattle(db,tx,PvpBattles(db,tx,"id=$1",battle.Id).Single(),"won",at,now,new List<CombatFrame>());
    }
}
