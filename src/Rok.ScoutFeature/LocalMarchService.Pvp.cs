using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.Persistence;

// Own rules local-pvp-v1 (docs/local-rules/pvp.md) on top of local-marches-v1 and
// local-combat-v1: attacks on foreign cities, marches and gatherers, garrison
// (reinforcement of alliance cities), rallies (also on barbarian forts), city wall
// durability/burning and peace shields. Every PvP state change runs under one
// transaction-level advisory gate (PvpLock) so multi-character battles never
// deadlock with march commands; battle rows, marches, stocks, hospital and the
// register objects change in ONE transaction, reports follow after the commit.
public sealed class LocalPvpSide
{
    public string Kind {get;set;}="march"; // march | city | npc
    public long Character {get;set;}
    public long Account {get;set;}
    public long March {get;set;}
    public long Npc {get;set;}
    public int Row {get;set;}
    public string Name {get;set;}="";
    public int HeroId {get;set;}
    public int HeroLevel {get;set;}
    public int HeroStar {get;set;}=1;
    public bool HeroAwaked {get;set;}
    public int HeroId2 {get;set;}
    public int HeroLevel2 {get;set;}
    public int HeroStar2 {get;set;}=1;
    public bool HeroAwaked2 {get;set;}
    public double HomeX {get;set;}
    public double HomeY {get;set;}
    public long Load {get;set;}
    public double AtkBonus {get;set;} // war fever attack bonus frozen at battle start (local-pvp-v1)
    public Dictionary<int,long> Start {get;set;}=new();
    public Dictionary<int,long> Units {get;set;}=new();
    public Dictionary<int,long> Wounded {get;set;}=new();
    public Dictionary<int,long> Dead {get;set;}=new();
    // local-combat-skills-v1 (combat.skills): rage, buffs, casts, skill damage and healed units of this participant.
    public LocalSkillState? Skill {get;set;}
    public long Total=>Units.Values.Sum();
}
public sealed record LocalPvpBattle(long Id,string Kind,long RallyId,long AttackerCharacter,long AttackerMarch,long TargetId,long DefenderCharacter,long DefenderMarch,
    string State,int Chases,long StartMs,int StartTick,long NextTickMs,int Ticks,long EndMs,double PosX,double PosY,double TargetX,double TargetY,
    List<LocalPvpSide> Atk,List<LocalPvpSide> Def,double AtkPending,double DefPending,string? WallJson,string LootJson,string ReportState,long CreatedMs);
public sealed record LocalPvpCity(long Character,double Durability,double DurabilityMax,bool Burning,long BurnUntilMs,long RepairCdMs,
    long ShieldEndMs,long ShieldItemStartMs,long ShieldItemEndMs,long NextUpdateMs,double Speed,long IntervalMs,int WallLevel);
public sealed record LocalPvpRally(long Id,long Alliance,long CaptainCharacter,long CaptainMarch,long TargetId,string TargetKind,long TargetCharacter,
    double TargetX,double TargetY,long PrepareMs,long PrepareStartMs,long PrepareEndMs,long MarchStartMs,long Capacity,int ApCost,string State,long BattleId,long CreatedMs);

public sealed partial class LocalMarchService
{
    // Original .ErrorCode values (1.1.12.20).
    public const int CannotUseShield=167,RepairCityWallCd=174,TargetCantBeRally=177,RallyTargetExist=178,PlayerRallyOnlyOnce=179,CantRallyReinforce=180,
        RallyNoFound=181,RallyTroopExist=182,RallyTroopLimit=183,RallyErr=184,RallySquareCantMove=191,TargetReinforceTroopLimit=210,ReinforceSameTarget=212,
        NoBuildingForReinforce=213,CastleInFightCantUseShield=269,HaveRallyTroopCantUseShield=270,HaveAttackMarchCantUseShield=271,SameAllianceCantAttack=289,
        DiffAllianceCantReinforce=290,CantAttackWithShield=5027,GemNotEnough=110,AsPlayerNoAlliance=1007;
    public const long PvpLock=726523201,PvpSchemaLock=726523202,FortLock=726523203;
    public LocalPvpRules? Pvp {get;private set;}
    private LocalMailStore? _pvpMail;
    private long _lastFortRefreshMs;
    private bool _fortsRebased;

    public const string PvpSchemaSql="""
        DO $$
        BEGIN
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_state_check' AND pg_get_constraintdef(oid) LIKE '%reinforcing%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_state_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_state_check CHECK(state IN ('moving','gathering','returning','stationed','fighting','reinforcing','rallying','done'));
          END IF;
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_marches'::regclass AND conname='local_marches_purpose_check' AND pg_get_constraintdef(oid) LIKE '%rallyjoin%') THEN
            ALTER TABLE local_marches DROP CONSTRAINT IF EXISTS local_marches_purpose_check;
            ALTER TABLE local_marches ADD CONSTRAINT local_marches_purpose_check CHECK(purpose IN ('gather','station','home','attack','pvp','reinforce','rally','rallyjoin'));
          END IF;
        END $$;
        ALTER TABLE local_marches ADD COLUMN IF NOT EXISTS rally_id bigint;
        CREATE INDEX IF NOT EXISTS local_marches_rally ON local_marches(rally_id) WHERE rally_id IS NOT NULL AND state<>'done';
        CREATE TABLE IF NOT EXISTS local_pvp_cities(
          character_id bigint PRIMARY KEY REFERENCES characters(id),
          durability double precision NOT NULL CHECK(durability>=0),durability_ms bigint NOT NULL,
          burn_until_ms bigint NOT NULL DEFAULT 0,repair_cd_ms bigint NOT NULL DEFAULT 0,
          shield_end_ms bigint NOT NULL DEFAULT 0,shield_item_start_ms bigint NOT NULL DEFAULT 0,shield_item_end_ms bigint NOT NULL DEFAULT 0,
          updated_ms bigint NOT NULL);
        ALTER TABLE local_pvp_cities ADD COLUMN IF NOT EXISTS warfever_end_ms bigint NOT NULL DEFAULT 0;
        CREATE TABLE IF NOT EXISTS local_pvp_shield_uses(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,account_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES characters(id),
          operation_key text NOT NULL,item_id integer NOT NULL,seconds bigint NOT NULL CHECK(seconds>0),start_ms bigint NOT NULL,end_ms bigint NOT NULL,
          rule_revision text NOT NULL,created_ms bigint NOT NULL,UNIQUE(character_id,operation_key));
        CREATE TABLE IF NOT EXISTS local_pvp_rallies(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL,
          captain_character bigint NOT NULL REFERENCES characters(id),captain_march bigint NOT NULL REFERENCES local_marches(id),
          target_id bigint NOT NULL,target_kind text NOT NULL CHECK(target_kind IN ('castle','fort')),target_character bigint NOT NULL DEFAULT 0,
          target_x double precision NOT NULL,target_y double precision NOT NULL,
          prepare_ms bigint NOT NULL,prepare_start_ms bigint NOT NULL,prepare_end_ms bigint NOT NULL,march_start_ms bigint NOT NULL DEFAULT 0,
          capacity bigint NOT NULL,ap_cost integer NOT NULL DEFAULT 0,
          state text NOT NULL CHECK(state IN ('preparing','marching','fighting','done','cancelled')),battle_id bigint,
          rule_revision text NOT NULL,rule_json jsonb NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS local_pvp_rallies_one_per_captain ON local_pvp_rallies(captain_character) WHERE state IN ('preparing','marching','fighting');
        CREATE INDEX IF NOT EXISTS local_pvp_rallies_due ON local_pvp_rallies(prepare_end_ms) WHERE state='preparing';
        CREATE TABLE IF NOT EXISTS local_pvp_battles(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
          kind text NOT NULL CHECK(kind IN ('castle','field','fort')),rally_id bigint,
          attacker_character bigint NOT NULL REFERENCES characters(id),attacker_march bigint NOT NULL REFERENCES local_marches(id),
          target_id bigint NOT NULL,defender_character bigint NOT NULL DEFAULT 0,defender_march bigint NOT NULL DEFAULT 0,
          state text NOT NULL CHECK(state IN ('marching','fighting','won','lost','retreated','cancelled')),chases integer NOT NULL DEFAULT 0,
          start_ms bigint NOT NULL DEFAULT 0,start_tick integer NOT NULL DEFAULT 0,next_tick_ms bigint NOT NULL DEFAULT 0,ticks integer NOT NULL DEFAULT 0,end_ms bigint NOT NULL DEFAULT 0,
          pos_x double precision NOT NULL DEFAULT 0,pos_y double precision NOT NULL DEFAULT 0,target_x double precision NOT NULL DEFAULT 0,target_y double precision NOT NULL DEFAULT 0,
          atk jsonb NOT NULL DEFAULT '[]',def jsonb NOT NULL DEFAULT '[]',atk_pending double precision NOT NULL DEFAULT 0,def_pending double precision NOT NULL DEFAULT 0,
          wall jsonb,loot jsonb NOT NULL DEFAULT '[]',
          report_state text NOT NULL DEFAULT 'none' CHECK(report_state IN ('none','pending','sent','skipped')),
          rule_revision text NOT NULL,rule_json jsonb NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS local_pvp_battles_one_active ON local_pvp_battles(attacker_march) WHERE state IN ('marching','fighting');
        CREATE INDEX IF NOT EXISTS local_pvp_battles_due ON local_pvp_battles(next_tick_ms) WHERE state='fighting';
        CREATE INDEX IF NOT EXISTS local_pvp_battles_report ON local_pvp_battles(id) WHERE report_state='pending';
        CREATE TABLE IF NOT EXISTS local_pvp_loot(
          march_id bigint NOT NULL REFERENCES local_marches(id),res_type integer NOT NULL CHECK(res_type BETWEEN 1 AND 4),
          amount bigint NOT NULL CHECK(amount>0),battle_id bigint NOT NULL,credited_ms bigint,PRIMARY KEY(march_id,res_type));
        CREATE TABLE IF NOT EXISTS local_pvp_ap(
          march_id bigint PRIMARY KEY REFERENCES local_marches(id),character_id bigint NOT NULL,cost integer NOT NULL CHECK(cost>=0),
          state text NOT NULL CHECK(state IN ('paid','consumed','refunded')),updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_pvp_forts(
          id bigint PRIMARY KEY CHECK(id BETWEEN 2000000000000 AND 2999999999999),
          row_id integer NOT NULL,level integer NOT NULL CHECK(level>0),x double precision NOT NULL,y double precision NOT NULL,
          units jsonb NOT NULL,max_units jsonb NOT NULL,
          state text NOT NULL CHECK(state IN ('alive','fighting','dead','expired')),rally_id bigint,origin text NOT NULL,
          created_ms bigint NOT NULL,expires_ms bigint NOT NULL,updated_ms bigint NOT NULL,removed_ms bigint,rule_revision text NOT NULL,
          CHECK((state IN ('dead','expired'))=(removed_ms IS NOT NULL)));
        CREATE INDEX IF NOT EXISTS local_pvp_forts_live ON local_pvp_forts(level) WHERE removed_ms IS NULL;
        CREATE TABLE IF NOT EXISTS local_pvp_reinforce_history(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,castle_character bigint NOT NULL,from_character bigint NOT NULL,
          march_id bigint NOT NULL,name text NOT NULL,troop_count bigint NOT NULL,created_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_pvp_reinforce_history_castle ON local_pvp_reinforce_history(castle_character,id);
        """;
    // local-pvp-v2 (feature/pvp-details): additive, idempotent; existing rows stay valid.
    public const string PvpDetailsSchemaSql="""
        ALTER TABLE local_pvp_cities ADD COLUMN IF NOT EXISTS newbie_broken_ms bigint NOT NULL DEFAULT 0;
        ALTER TABLE local_pvp_cities ADD COLUMN IF NOT EXISTS newbie_end_ms bigint NOT NULL DEFAULT 0;
        DO $$
        BEGIN
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_pvp_battles'::regclass AND conname='local_pvp_battles_kind_check' AND pg_get_constraintdef(oid) LIKE '%building%') THEN
            ALTER TABLE local_pvp_battles DROP CONSTRAINT IF EXISTS local_pvp_battles_kind_check;
            ALTER TABLE local_pvp_battles ADD CONSTRAINT local_pvp_battles_kind_check CHECK(kind IN ('castle','field','fort','building'));
          END IF;
          IF NOT EXISTS(SELECT 1 FROM pg_constraint WHERE conrelid='local_pvp_rallies'::regclass AND conname='local_pvp_rallies_target_kind_check' AND pg_get_constraintdef(oid) LIKE '%building%') THEN
            ALTER TABLE local_pvp_rallies DROP CONSTRAINT IF EXISTS local_pvp_rallies_target_kind_check;
            ALTER TABLE local_pvp_rallies ADD CONSTRAINT local_pvp_rallies_target_kind_check CHECK(target_kind IN ('castle','fort','building'));
          END IF;
        END $$;
        CREATE TABLE IF NOT EXISTS local_pvp_details_meta(key text PRIMARY KEY,value_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_pvp_details_done(
          battle_id bigint PRIMARY KEY,capped bigint NOT NULL DEFAULT 0,kills bigint NOT NULL DEFAULT 0,rule_revision text NOT NULL,created_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_pvp_plunder_daily(
          character_id bigint NOT NULL REFERENCES characters(id),day integer NOT NULL,amount bigint NOT NULL CHECK(amount>=0),updated_ms bigint NOT NULL,
          PRIMARY KEY(character_id,day));
        CREATE TABLE IF NOT EXISTS local_pvp_kill_stats(
          character_id bigint PRIMARY KEY REFERENCES characters(id),
          kill_t1 bigint NOT NULL DEFAULT 0,kill_t2 bigint NOT NULL DEFAULT 0,kill_t3 bigint NOT NULL DEFAULT 0,kill_t4 bigint NOT NULL DEFAULT 0,kill_t5 bigint NOT NULL DEFAULT 0,
          lost bigint NOT NULL DEFAULT 0,dead bigint NOT NULL DEFAULT 0,wins bigint NOT NULL DEFAULT 0,losses bigint NOT NULL DEFAULT 0,updated_ms bigint NOT NULL);
        CREATE TABLE IF NOT EXISTS local_pvp_stay(march_id bigint PRIMARY KEY REFERENCES local_marches(id),created_ms bigint NOT NULL,applied_leg integer NOT NULL DEFAULT 0);
        CREATE TABLE IF NOT EXISTS local_pvp_relocations(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
          from_x double precision NOT NULL,from_y double precision NOT NULL,to_x double precision NOT NULL,to_y double precision NOT NULL,
          reason text NOT NULL,rule_revision text NOT NULL,created_ms bigint NOT NULL);
        CREATE INDEX IF NOT EXISTS local_pvp_relocations_character ON local_pvp_relocations(character_id,id);
        """;

    // Switches local-pvp-v1 on (additive, idempotent schema). Needs local-combat-v1.
    public void EnablePvp(LocalPvpRules rules,LocalMailStore? mail)
    {
        if(Combat is null)throw new InvalidOperationException("local-pvp-v1 requires local-combat-v1");
        Pvp=rules;_pvpMail=rules.Settings.ReportMail?mail:null;
        Run(db=>
        {
            using var tx=db.BeginTransaction();
            Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",PvpSchemaLock);
            Exec(db,tx,PvpSchemaSql);Exec(db,tx,FortSchemaSql);Exec(db,tx,GarrisonSchemaSql);Exec(db,tx,TransportSchemaSql); // + local-fort-v1 reward columns, feature/garrison
            if(rules.Details is not null)
            {
                // local-pvp-v2: additive tables; battles finished before the first enable are never re-evaluated (kill stats, plunder limit).
                Exec(db,tx,PvpDetailsSchemaSql);Exec(db,tx,WarAlertSchemaSql);
                Exec(db,tx,"INSERT INTO local_pvp_details_meta(key,value_ms) VALUES('enabled_since',$1) ON CONFLICT(key) DO NOTHING",NowMs);
            }
            tx.Commit();return 0;
        });
        AllianceOfCharacter=AllianceIdOf;
        World.CastleDecorator=DecorateCastle;
        World.ShieldEnd=c=>Read(db=>ShieldEnd(db,null,c)) is var end && end>NowMs?end:0L;
        World.BarfortLevelMax=()=>BarfortLevelMax; // local-fort-v1: fort tab of the map search
        EnsureStrongholdForts(); // local-kvk-combat-v1
    }
    private LocalPvpRules P=>Pvp??throw new InvalidOperationException("local-pvp-v1 is disabled");
    // Serializes every PvP-relevant march transaction (own rule: no deadlocks between multi-character battles).
    private void PvpGate(NpgsqlConnection db,NpgsqlTransaction tx){if(Pvp is not null)Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",PvpLock);}

    // ---------------------------------------------------------------- alliance identity
    public Func<long,long>? AllianceOfCharacter {get;private set;}
    private long AllianceIdOf(long character)=>Read(db=>AllianceIdOf(db,null,character));
    private static long AllianceIdOf(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_alliance_members') IS NOT NULL") is not true)return 0;
        return Scalar(db,tx,"SELECT m.alliance_id FROM local_alliance_members m JOIN local_alliances a ON a.id=m.alliance_id WHERE m.character_id=$1 AND a.disbanded_ms IS NULL",character) is long a?a:0;
    }
    private static (long Id,string Name,string Abbr,string Logo)? AllianceInfo(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        if(alliance<=0)return null;
        using var c=Cmd(db,tx,"SELECT name,abbr,logo FROM local_alliances WHERE id=$1",alliance);
        using var r=c.ExecuteReader();
        return r.Read()?(alliance,r.GetString(0),r.GetString(1),r.GetString(2)):null;
    }
    private static bool SameAlliance(NpgsqlConnection db,NpgsqlTransaction? tx,long a,long b)
    {
        if(a==b)return true;
        var x=AllianceIdOf(db,tx,a);return x>0 && x==AllianceIdOf(db,tx,b);
    }
    private static long[] AllianceMembers(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        if(alliance<=0)return [];
        using var c=Cmd(db,tx,"SELECT character_id FROM local_alliance_members WHERE alliance_id=$1 ORDER BY character_id",alliance);
        using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list.ToArray();
    }

    // ---------------------------------------------------------------- city wall and shield state
    private static int BuildingLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int type)
        =>Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind=$2 AND coalesce(state,1) IN (1,2)",character,type.ToString(CultureInfo.InvariantCulture)) is int l?l:0;
    private static int WallLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Math.Max(1,BuildingLevel(db,tx,character,6));
    // Lazy wall model: durability at durability_ms; while burning it falls by BurnDown per
    // interval (client CityWallNtf: durabilityStamp + floor((t-next)/interval+1)*speed).
    public LocalPvpCity City(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        var level=WallLevel(db,tx,character);var max=P.WallMax(level);
        (double Dur,long At,long Burn,long Cd,long Shield,long ShieldStart,long ShieldEnd)? row=null;
        using(var c=Cmd(db,tx,"SELECT durability,durability_ms,burn_until_ms,repair_cd_ms,shield_end_ms,shield_item_start_ms,shield_item_end_ms FROM local_pvp_cities WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())
            if(r.Read())row=(Math.Min(max,r.GetDouble(0)),r.GetInt64(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5),r.GetInt64(6));
        var newbie=NewbieEnd(db,tx,character,now); // local-pvp-v2: the newbie shield shows as an ordinary shield (no item times)
        if(row is not { } x)return new(character,max,max,false,0,0,newbie,0,0,now,0,P.WallIntervalMs,level);
        var current=WallAt(x.Dur,x.At,x.Burn,now);
        var burning=x.Burn>now && current>0;
        var next=burning?x.At+((now-x.At)/P.WallIntervalMs+1)*P.WallIntervalMs:now;
        // Stamp for the client: the value at the last whole interval before 'next'.
        var stamp=burning?WallAt(x.Dur,x.At,x.Burn,next-P.WallIntervalMs):current;
        return new(character,stamp,max,burning,x.Burn,x.Cd,Math.Max(x.Shield,newbie),x.ShieldStart,x.ShieldEnd,next,burning?-P.BurnDown:0,P.WallIntervalMs,level);
    }
    // ---------------------------------------------------------------- local-pvp-v2 newbie shield
    // Own rule: a city is protected from the creation of its character for pvp.details.newbieShield.seconds (0 = gdconst
    // Newbie_Shield_Time_Limit, 172 800 s) while its City Hall is below maxHallLevel (10); it ends early when the owner attacks,
    // rallies or joins a rally against a city (breaksOnAttack). Shown and enforced exactly like a peace shield (5027).
    public long NewbieEnd(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        if(Pvp?.Details is not {NewbieEnabled:true} d || P.NewbieSeconds<=0)return 0;
        if(Scalar(db,tx,"SELECT newbie_broken_ms FROM local_pvp_cities WHERE character_id=$1",character) is long broken && broken>0)return 0;
        if(HallLevel(db,tx,character)>=d.NewbieMaxHall)return 0;
        if(Scalar(db,tx,"SELECT (extract(epoch FROM created_at)*1000)::bigint FROM characters WHERE id=$1",character) is not long created)return 0;
        var end=checked(created+P.NewbieSeconds*1000);
        return end>now?end:0;
    }
    public long NewbieEnd(long character)=>Read(db=>NewbieEnd(db,null,character,NowMs));
    private double WallAt(double durability,long atMs,long burnUntilMs,long now)
    {
        if(burnUntilMs<=atMs || now<=atMs)return durability;
        var until=Math.Min(now,burnUntilMs);
        var steps=Math.Max(0,(until-atMs)/P.WallIntervalMs);
        return Math.Max(0,durability-steps*P.BurnDown);
    }
    public double CurrentDurability(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        var max=P.WallMax(WallLevel(db,tx,character));
        using var c=Cmd(db,tx,"SELECT durability,durability_ms,burn_until_ms FROM local_pvp_cities WHERE character_id=$1",character);
        using var r=c.ExecuteReader();
        return r.Read()?Math.Min(max,WallAt(r.GetDouble(0),r.GetInt64(1),r.GetInt64(2),now)):max;
    }
    private void EnsureCity(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
        =>Exec(db,tx,"INSERT INTO local_pvp_cities(character_id,durability,durability_ms,updated_ms) VALUES($1,$2,$3,$3) ON CONFLICT DO NOTHING",
            character,P.WallMax(WallLevel(db,tx,character)),now);
    // Re-bases the stored value to 'now' (keeps an ongoing burn) and applies a change.
    private double SetWall(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now,double delta,long? burnUntil=null,long? repairCd=null)
    {
        EnsureCity(db,tx,character,now);
        var current=CurrentDurability(db,tx,character,now);
        var max=P.WallMax(WallLevel(db,tx,character));
        var value=Math.Clamp(current+delta,0,max);
        var burn=burnUntil??(Scalar(db,tx,"SELECT burn_until_ms FROM local_pvp_cities WHERE character_id=$1",character) as long? ?? 0);
        if(value<=0)burn=0; // Own rule: a wall at 0 stops burning; no forced relocation.
        Exec(db,tx,"UPDATE local_pvp_cities SET durability=$2,durability_ms=$3,burn_until_ms=$4,repair_cd_ms=coalesce($5,repair_cd_ms),updated_ms=$3 WHERE character_id=$1",
            character,value,now,burn,(object?)repairCd??DBNull.Value);
        return value;
    }
    public long ShieldEnd(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Math.Max(Scalar(db,tx,"SELECT shield_end_ms FROM local_pvp_cities WHERE character_id=$1",character) as long? ?? 0,NewbieEnd(db,tx,character,NowMs));
    private void BreakShield(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        // local-pvp-v2: an attack also ends the newbie shield (breaksOnAttack), independent of breakOwnShield.
        if(Pvp?.Details is {NewbieEnabled:true,NewbieBreaksOnAttack:true} && NewbieEnd(db,tx,character,now)>now)
        {
            EnsureCity(db,tx,character,now);
            Exec(db,tx,"UPDATE local_pvp_cities SET newbie_broken_ms=$2,newbie_end_ms=0,updated_ms=$2 WHERE character_id=$1",character,now);
            RawEvent(db,tx,character,0,"shield",now);TouchCastle(db,tx,character);
            Audit(db,tx,character,"local_pvp_newbie_shield_broken","reason:attack",now);
        }
        if(!P.Settings.BreakOwnShield || (Scalar(db,tx,"SELECT shield_end_ms FROM local_pvp_cities WHERE character_id=$1",character) as long? ?? 0)<=now)return;
        Exec(db,tx,"UPDATE local_pvp_cities SET shield_end_ms=0,shield_item_start_ms=0,shield_item_end_ms=0,updated_ms=$2 WHERE character_id=$1",character,now);
        RawEvent(db,tx,character,0,"shield",now);TouchCastle(db,tx,character);
    }
    private static void TouchCastle(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is not null)WorldObjectRegistry.Touch(db,tx,WorldCharIds.Castle(character));
    }

    // Peace shield item (applied inside the inventory transaction of CityUpgradeStore.UseShieldItem).
    public int ShieldDenial(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        if(Pvp is null || !P.Settings.ShieldEnabled)return Forbidden;
        PvpGate(db,tx);
        if(WarfeverEnd(db,tx,character)>now)return WarfeverCantUseShield; // client: no peace shield during war fever
        if(CastleBattle(db,tx,character) is not null)return CastleInFightCantUseShield;
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND state<>'done' AND purpose IN ('rally','rallyjoin'))",character) is true)return HaveRallyTroopCantUseShield;
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND state<>'done' AND purpose='pvp')",character) is true)return HaveAttackMarchCantUseShield;
        return Ok;
    }
    public (long Start,long End) ApplyShield(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,int item,long seconds,string key,long now)
    {
        PvpGate(db,tx);EnsureCity(db,tx,character,now);
        var old=ShieldEnd(db,tx,character);
        var end=Math.Max(old,checked(now+seconds*1000));
        Exec(db,tx,"UPDATE local_pvp_cities SET shield_end_ms=$2,shield_item_start_ms=$3,shield_item_end_ms=$2,updated_ms=$3 WHERE character_id=$1",character,end,now);
        Exec(db,tx,"INSERT INTO local_pvp_shield_uses(account_id,character_id,operation_key,item_id,seconds,start_ms,end_ms,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$6)",
            account,character,key,item,seconds,now,end,P.Revision);
        RawEvent(db,tx,character,0,"shield",now);TouchCastle(db,tx,character);
        return(now,end);
    }

    // ---------------------------------------------------------------- castle presentation (WorldMapService.CastleDecorator)
    private Dictionary<string,object?> DecorateCastle(long character,Dictionary<string,object?> castle)
    {
        try
        {
            return Read(db=>
            {
                var now=NowMs;var city=City(db,null,character,now);
                if(castle.GetValueOrDefault("Char") is Dictionary<string,object?> ch && AllianceInfo(db,null,AllianceIdOf(db,null,character)) is { } a)
                {
                    var copy=new Dictionary<string,object?>(ch){["AllianceId"]=a.Id,
                        ["Alliance"]=new Dictionary<string,object?>{["Id"]=a.Id,["Name"]=a.Name,["Abbr"]=a.Abbr,["Logo"]=a.Logo}};
                    castle["Char"]=copy;
                }
                // ShieldEndTime is milliseconds (WorldMapHandler._CalcShieldClientData compares it with ServerTimeForSession).
                castle["ShieldEndTime"]=city.ShieldEndMs>now?city.ShieldEndMs:0L;
                castle["Durability"]=CurrentDurability(db,null,character,now);castle["MaxDurability"]=city.DurabilityMax;
                castle["State"]=city.Burning?2:1;
                castle["IsFighting"]=CastleBattle(db,null,character) is not null;
                return castle;
            });
        }
        catch(Exception e) when(e is NpgsqlException or InvalidOperationException){_logger?.LogInformation("Castle decoration skipped: {Error}",e.GetType().Name);return castle;}
    }

    // ---------------------------------------------------------------- targets (from ResolveTarget)
    // Returns null when PvP does not handle the target (caller keeps the old rule).
    private Target? ResolvePvpTarget(NpgsqlConnection db,NpgsqlTransaction tx,long character,long targetId)
    {
        if(Pvp is null)return null;
        var now=NowMs;
        switch(WorldCharIds.KindOf(targetId))
        {
            case WorldObjectKind.Castle:
            {
                var owner=WorldCharIds.CharacterOfCastle(targetId);
                if(owner==character)return null;
                if(WorldObjectRegistry.Get(db,tx,targetId) is not { } castle)return new(TargetNoFound);
                if(SameAlliance(db,tx,character,owner))
                {
                    if(!P.Settings.ReinforceEnabled)return new(CannotMoveToTarget);
                    return new(Ok,"reinforce",targetId,castle.X,castle.Y);
                }
                if(!P.Settings.AttackCastles)return new(CannotMoveToTarget);
                if(ShieldEnd(db,tx,owner)>now)
                {
                    _logger?.LogInformation("PvP attack on shielded castle of character {Owner} by character {Attacker} refused: 5027",owner,character);
                    return new(CantAttackWithShield);
                }
                return new(Ok,"pvp",targetId,castle.X,castle.Y);
            }
            case WorldObjectKind.March:
            {
                if(!P.Settings.AttackMarches)return new(CannotMoveToTarget);
                var t=Marches(db,tx,"m.id=$1",targetId).SingleOrDefault();
                if(t is null || !t.Active || WorldObjectRegistry.Get(db,tx,targetId) is null)return new(TargetNoFound);
                if(t.Character==character)return new(CannotMoveToTarget);
                if(SameAlliance(db,tx,character,t.Character))return new(SameAllianceCantAttack);
                if(t.State is not ("moving" or "returning" or "stationed"))return new(TargetCannotAttack);
                var p=t.PositionAt(now);
                return new(Ok,"pvp",t.Id,p.X,p.Y);
            }
            case WorldObjectKind.Resource:
            {
                var node=Node(db,tx,targetId,false);
                if(node?.OccupiedBy is not long occupant)return null; // free field: gathering rules
                var g=Marches(db,tx,"m.id=$1",occupant).SingleOrDefault();
                if(g is null || g.Character==character)return new(RssNoPermit);
                if(!P.Settings.AttackGatherers)return new(RssNoPermit);
                if(SameAlliance(db,tx,character,g.Character))return new(SameAllianceCantAttack);
                return new(Ok,"pvp",node.Id,node.X,node.Y);
            }
            case WorldObjectKind.Npc:
                if(ResolveStrongholdGarrison(db,tx,character,targetId) is { } garrison)return garrison; // local-kvk-season-v1 player garrison
                // Barbarian forts are rally-only (barbarian_Barbarian CanRally); a direct attack is refused.
                if(Fort(db,tx,targetId,false) is not null)return new(TargetCannotAttack);
                return null;
        }
        return null;
    }
    // Reinforcement capacity (buildingfunction_alliancecenter.DefCapacity of the target city).
    public (long Limit,long Count) ReinforceLoad(NpgsqlConnection db,NpgsqlTransaction? tx,long castleCharacter)
    {
        var limit=P.Reinforcement(BuildingLevel(db,tx,castleCharacter,LocalPvpRules.BuildingAllianceCenter));
        var count=(long)Scalar(db,tx,"""
            SELECT coalesce(sum(u.unit_count),0)::bigint FROM local_marches m JOIN local_march_units u ON u.march_id=m.id
            WHERE m.target_id=$1 AND ((m.state='reinforcing') OR (m.state='moving' AND m.purpose='reinforce'))
            """,WorldCharIds.Castle(castleCharacter))!;
        return(limit,count);
    }
    private void CheckReinforce(NpgsqlConnection db,NpgsqlTransaction tx,long character,long castleId,long units)
    {
        if(IsStrongholdGarrisonTarget(castleId)){CheckStrongholdReinforce(db,tx,character,castleId,units);return;} // local-kvk-season-v1
        var owner=WorldCharIds.CharacterOfCastle(castleId);
        var (limit,count)=ReinforceLoad(db,tx,owner);
        if(limit<=0)throw new LocalMarchDeniedException(NoBuildingForReinforce);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_marches WHERE character_id=$1 AND target_id=$2 AND ((state='reinforcing') OR (state='moving' AND purpose='reinforce')))",character,castleId) is true)
            throw new LocalMarchDeniedException(ReinforceSameTarget);
        if(count+units>limit)throw new LocalMarchDeniedException(TargetReinforceTroopLimit);
    }
    // Attack: battle row 'marching'; the attacker loses its own shield (own rule breakOwnShield).
    private void ChargePvp(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long targetId,double targetX,double targetY,long now)
    {
        var kind=WorldCharIds.KindOf(targetId) switch{WorldObjectKind.Castle=>"castle",_=>"field"};
        var defender=kind=="castle"?WorldCharIds.CharacterOfCastle(targetId):0L;
        Exec(db,tx,"""
            INSERT INTO local_pvp_battles(kind,attacker_character,attacker_march,target_id,defender_character,state,target_x,target_y,rule_revision,rule_json,created_ms,updated_ms)
            VALUES($1,$2,$3,$4,$5,'marching',$6,$7,$8,$9::jsonb,$10,$10)
            """,kind,m.Character,m.Id,targetId,defender,targetX,targetY,P.Revision,PvpRuleJson(),now);
        BreakShield(db,tx,m.Character,now);
        if(kind=="castle")StartWarfever(db,tx,m.Character,now);
        if(defender>0)RawEvent(db,tx,defender,m.Id,"under-attack",now);
        Event(db,tx,m,"pvp",now);
    }
    private string PvpRuleJson()=>JsonSerializer.Serialize(new{revision=P.Revision,combat=C.Revision,tickMs=C.Settings.TickMs,maxTicks=P.Settings.MaxTicks,
        perSqrt=C.Settings.DamagePerSqrtUnit,factor=P.Settings.DamageFactor,npcFactor=C.Settings.NpcDamageFactor,heroBonus=C.Settings.HeroLevelAttackBonus,
        atkDead=P.Settings.AttackerDeadShare,defDead=P.Settings.DefenderDeadShare,plunder=P.Settings.PlunderEnabled,share=P.Settings.PlunderShare,
        wallHit=P.WallHit,burnMs=P.BurnMs,burnDown=P.BurnDown,interval=P.WallIntervalMs});
    // Where the attacker meets a moving target: iterate the arrival time against the target's leg.
    private (double X,double Y) Intercept(LocalMarch target,double fromX,double fromY,double speed,long now)
    {
        var p=target.PositionAt(now);
        for(var i=0;i<6;i++)
        {
            var t=now+LocalMarchRules.TravelMs(WorldCastlePlacement.Distance(fromX,fromY,p.X,p.Y),speed);
            p=target.PositionAt(t);
        }
        return Clamp(p);
    }
    private Target ApproachPvp(Target t,double fromX,double fromY,double speed)
    {
        if(Pvp is null || t.Purpose!="pvp")return t;
        if(WorldCharIds.KindOf(t.Id)==WorldObjectKind.March && Read(db=>Marches(db,null,"m.id=$1",t.Id).SingleOrDefault()) is { } target)
        {
            var (ix,iy)=Intercept(target,fromX,fromY,speed,NowMs);
            t=t with{X=ix,Y=iy};
        }
        var d=WorldCastlePlacement.Distance(fromX,fromY,t.X,t.Y);var gap=P.Settings.AttackDistance;
        if(d<=gap || gap<=0)return t;
        var (x,y)=Clamp((t.X+(fromX-t.X)/d*gap,t.Y+(fromY-t.Y)/d*gap));
        return t with{X=x,Y=y};
    }

    // ---------------------------------------------------------------- reinforcement arrival / leave
    private LocalMarch ArriveReinforce(NpgsqlConnection db,NpgsqlTransaction tx,LocalMarch m,long at,long now)
    {
        if(IsStrongholdGarrisonTarget(m.TargetId))return ArriveStrongholdGarrison(db,tx,m,at,now); // local-kvk-season-v1
        var owner=WorldCharIds.KindOf(m.TargetId)==WorldObjectKind.Castle?WorldCharIds.CharacterOfCastle(m.TargetId):0;
        var castle=owner>0?WorldObjectRegistry.Get(db,tx,m.TargetId):null;
        var (limit,count)=owner>0?ReinforceLoad(db,tx,owner):(0,0);
        // count includes this march (moving, purpose reinforce): the limit is checked once more on arrival.
        if(castle is null || !SameAlliance(db,tx,m.Character,owner) || limit<=0 || count>limit)
            return AdvanceOne(db,tx,GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,at,"reinforce-refused"),now);
        var inside=m with{State="reinforcing",FromX=castle.X,FromY=castle.Y,ToX=castle.X,ToY=castle.Y,LegStartMs=at,LegEndMs=at};
        Save(db,tx,inside,now);
        if(WorldObjectRegistry.Get(db,tx,m.Id) is not null)WorldObjectRegistry.Remove(db,tx,m.Id);
        Event(db,tx,inside,"reinforce",now);
        RawEvent(db,tx,owner,m.Id,"reinforce-in:"+Key(m.Id),now);
        Exec(db,tx,"INSERT INTO local_pvp_reinforce_history(castle_character,from_character,march_id,name,troop_count,created_ms) VALUES($1,$2,$3,$4,$5,$6)",
            owner,m.Character,m.Id,m.PlayerName,m.Units.Sum(u=>u.Count),at);
        Audit(db,tx,m.Character,"local_pvp_reinforce",$"march:{m.Id},castle:{m.TargetId},units:{m.Units.Sum(u=>u.Count)}",now);
        ScheduleTestRaid(db,tx,owner,castle,at,now); // feature/garrison test aid (off by default)
        return inside;
    }
    // 1168 (city owner sends a reinforcement home) and 1370 (kick).
    public LocalMarchResult SendReinforcementHome(long account,long character,long troopId)=>Run(db=>
    {
        using var tx=db.BeginTransaction();
        PvpGate(db,tx);Lock(db,tx,account,character);
        var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",troopId).SingleOrDefault();
        if(m is null || m.State!="reinforcing" || m.TargetId!=WorldCharIds.Castle(character))return new LocalMarchResult(BadTroopId);
        if(CastleBattle(db,tx,character) is not null)return new LocalMarchResult(Forbidden);
        var home=GoHome(db,tx,m with{Purpose="station"},m.ToX,m.ToY,NowMs,"reinforce-home");
        tx.Commit();return new LocalMarchResult(Ok,home);
    });
    public IReadOnlyList<LocalMarch> Reinforcements(long castleCharacter,bool moving)=>Read(db=>Marches(db,null,
        moving?"m.target_id=$1 AND m.state='moving' AND m.purpose='reinforce' ORDER BY m.id":"m.target_id=$1 AND m.state='reinforcing' ORDER BY m.id",WorldCharIds.Castle(castleCharacter)));
    public (long Limit,long Count) ReinforceBrief(long castleId)
    {
        if(WorldCharIds.KindOf(castleId)!=WorldObjectKind.Castle)return(0,0);
        return Read(db=>ReinforceLoad(db,null,WorldCharIds.CharacterOfCastle(castleId)));
    }
    public IReadOnlyList<(string Name,long Count,long Ms)> ReinforceHistory(long castleCharacter)=>Read(db=>
    {
        using var c=Cmd(db,null,"SELECT name,troop_count,created_ms FROM local_pvp_reinforce_history WHERE castle_character=$1 ORDER BY id DESC LIMIT 50",castleCharacter);
        using var r=c.ExecuteReader();var list=new List<(string,long,long)>();while(r.Read())list.Add((r.GetString(0),r.GetInt64(1),r.GetInt64(2)));return list;
    });

    // ---------------------------------------------------------------- wall commands (1033 extinguish, 1034 repair)
    public (int Code,LocalPvpCity? City,long? Gems) Extinguish(long account,long character)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);Lock(db,tx,account,character);EnsureCity(db,tx,character,now);
        var city=City(db,tx,character,now);
        if(!city.Burning){tx.Rollback();return(Forbidden,(LocalPvpCity?)null,(long?)null);}
        var cost=P.Settings.ExtinguishGems;
        if(cost>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,(long)cost)!=1)
        {tx.Rollback();return(GemNotEnough,null,null);}
        SetWall(db,tx,character,now,0,burnUntil:now);
        RawEvent(db,tx,character,0,"wall",now);TouchCastle(db,tx,character);
        Audit(db,tx,character,"local_pvp_extinguish",$"gems:{cost}",now);
        var after=City(db,tx,character,now);
        var gems=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'",character) as long?;
        tx.Commit();return(Ok,after,gems);
    });
    public (int Code,LocalPvpCity? City) RepairWall(long account,long character)=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);Lock(db,tx,account,character);EnsureCity(db,tx,character,now);
        var city=City(db,tx,character,now);
        if(city.RepairCdMs>now){tx.Rollback();return(RepairCityWallCd,(LocalPvpCity?)null);}
        if(CurrentDurability(db,tx,character,now)>=city.DurabilityMax){tx.Rollback();return(Forbidden,null);}
        SetWall(db,tx,character,now,P.RepairUp,repairCd:checked(now+P.Settings.RepairCooldownSeconds*1000L));
        RawEvent(db,tx,character,0,"wall",now);TouchCastle(db,tx,character);
        Audit(db,tx,character,"local_pvp_wall_repair",$"up:{P.RepairUp}",now);
        var after=City(db,tx,character,now);tx.Commit();return(Ok,after);
    });
    public LocalPvpCity CityState(long character)=>Read(db=>City(db,null,character,NowMs));

    // ---------------------------------------------------------------- war fever (Kriegsrausch)
    // Client: BuffHandler source 'warfever', buff 3000 (buffcount Troops_ATK), Expire in seconds; the
    // duration by city hall level is quickitems_Warfever.Time. Own rule: started by every attack/rally/join
    // against a city, prolonged to max(old, now+Time); blocks peace shields (262) and adds AtkBonus in battles.
    public const int WarfeverCantUseShield=262;
    public static long WarfeverEnd(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>Scalar(db,tx,"SELECT warfever_end_ms FROM local_pvp_cities WHERE character_id=$1",character) as long? ?? 0;
    public long WarfeverEnd(long character)=>Read(db=>WarfeverEnd(db,null,character));
    private void StartWarfever(NpgsqlConnection db,NpgsqlTransaction tx,long character,long now)
    {
        var seconds=P.WarfeverSeconds(HallLevel(db,tx,character));
        if(seconds<=0)return;
        EnsureCity(db,tx,character,now);
        Exec(db,tx,"UPDATE local_pvp_cities SET warfever_end_ms=greatest(warfever_end_ms,$2),updated_ms=$3 WHERE character_id=$1",character,checked(now+seconds*1000),now);
        RawEvent(db,tx,character,0,"warfever",now);
    }
    private void ApplyWarfever(NpgsqlConnection db,NpgsqlTransaction tx,IEnumerable<LocalPvpSide> sides,long at)
    {
        if(!P.Settings.WarfeverEnabled)return;
        foreach(var s in sides)if(s.Kind!="npc" && s.Character>0 && WarfeverEnd(db,tx,s.Character)>at)s.AtkBonus=P.Settings.WarfeverAtk;
    }
    public byte[] WarfeverFrame(long character)
    {
        if(Pvp is null || !P.Settings.WarfeverEnabled)return [];
        var end=WarfeverEnd(character);var active=end>NowMs;
        return _protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]="warfever",["Buff"]=new Dictionary<string,object?>{["Nodes"]=active?new object[]
        {
            new Dictionary<string,object?>{["Key"]="warfever."+Key(P.Settings.WarfeverBuffId),["Op"]=2,["Type"]=P.Settings.WarfeverBuffId,["Vf"]=P.Settings.WarfeverAtk,["Expire"]=end/1000}
        }:Array.Empty<object>()}});
    }

    // ---------------------------------------------------------------- owner pushes
    // CityWallNtf 1035 (WorldMapHandler protos 194/196/197): Durability is the stamp, the client
    // adds floor((t-NextUpdateTime)/Interval+1)*Speed itself; StateEndTime is the absolute burn end (ms).
    public byte[] CityWallFrame(LocalPvpCity city)
    {
        var ntf=new Dictionary<string,object?>
        {
            ["Durability"]=city.Durability,["DurabilityMax"]=city.DurabilityMax,["State"]=city.Burning?2:1,["RepairCDEndTime"]=city.RepairCdMs,
            ["NextUpdateTime"]=city.NextUpdateMs,["Speed"]=city.Speed,["Interval"]=city.IntervalMs,["MainHero"]=0,["AssitHero"]=0,["CurMainHero"]=0,["CurAssitHero"]=0,
            ["CharId"]=WorldCharIds.Castle(city.Character),["StateEndTime"]=city.Burning?city.BurnUntilMs:0L
        };
        PatchCityWall(ntf,city.Character); // local-wall-commander-v1 (LocalWallCommander.cs)
        return _protocol.Frame("ApiCityWallNtf",ntf);
    }
    // ShieldUpdateNtf 1006 (WorldMapHandler 193, BuffHandler 15): times in milliseconds.
    public byte[] ShieldFrame(LocalPvpCity city)
    {
        var active=city.ShieldEndMs>NowMs;
        return _protocol.Frame("ApiShieldUpdateNtf",new Dictionary<string,object?>
        {
            ["CharId"]=WorldCharIds.Castle(city.Character),["ShieldEndTime"]=active?city.ShieldEndMs:0L,["Tick"]=World.Tick,
            ["ShieldItemStartTime"]=active?city.ShieldItemStartMs:0L,["ShieldItemEndTime"]=active?city.ShieldItemEndMs:0L
        });
    }
    public byte[] PvpLoginFrames(long character)
    {
        if(Pvp is null)return [];
        PublishNewbie(character); // local-pvp-v2: remember the shown newbie shield end (its expiry is pushed later)
        var city=CityState(character);
        return ShieldFrame(city).Concat(CityWallFrame(city)).Concat(WarfeverFrame(character)).Concat(AlertLoginFrames(character)).ToArray();
    }
    public byte[] PvpOwnerFrames(long character,IReadOnlyList<LocalMarchEvent> events)
    {
        if(Pvp is null || events.Count==0)return [];
        using var output=new MemoryStream();
        var kinds=events.Select(e=>e.Kind).ToArray();
        if(kinds.Any(k=>k is "shield" or "wall"))
        {
            var city=CityState(character);
            if(kinds.Contains("shield"))output.Write(ShieldFrame(city));
            if(kinds.Contains("wall"))output.Write(CityWallFrame(city));
        }
        if(kinds.Contains("warfever"))output.Write(WarfeverFrame(character));
        foreach(var kind in kinds.Where(k=>k.StartsWith("rally:",StringComparison.Ordinal)).Distinct())
        {
            if(!long.TryParse(kind[6..],NumberStyles.None,CultureInfo.InvariantCulture,out var id) || Rally(id) is not { } r)continue;
            if(r.State is "preparing" or "marching" or "fighting")
            {
                var mine=Read(db=>AllianceIdOf(db,null,character))==r.Alliance;
                output.Write(_protocol.Frame(mine?"ApiRallyUpdateNtf":"ApiBeRallyUpdateNtf",MapRally(r)));
            }
            else output.Write(_protocol.Frame("ApiRallyCancelNtf",new Dictionary<string,object?>{["Captain"]=WorldCharIds.Castle(r.CaptainCharacter),["Tick"]=World.Tick}));
        }
        foreach(var kind in kinds.Where(k=>k.StartsWith("reinforce-in:",StringComparison.Ordinal)).Distinct())
            if(long.TryParse(kind[13..],NumberStyles.None,CultureInfo.InvariantCulture,out var id) && Get(id) is {State:"reinforcing"} g)
                output.Write(_protocol.Frame("ApiBeReinforceNtf",Troop(g)));
        // local-pvp-v2: war alerts (AlertNtf / AllianceAlertNtf and their dismissals) and the forced relocation (RelocateNtf).
        if(P.Details is not null)
        {
            output.Write(AlertOwnerFrames(character,kinds));
            if(kinds.Contains("relocated"))output.Write(RelocationFrame(character));
            if(kinds.Contains("pvp-resources"))output.Write(ResourcesFrame(character)); // plunder limit refund / take-back
        }
        return output.ToArray();
    }

    // ---------------------------------------------------------------- small helpers
    private static string Key(long id)=>id.ToString(CultureInfo.InvariantCulture);
    private static readonly JsonSerializerOptions SideJson=new();
    private static string SidesJson(List<LocalPvpSide> sides)=>JsonSerializer.Serialize(sides,SideJson);
    private static List<LocalPvpSide> Sides(string json)=>JsonSerializer.Deserialize<List<LocalPvpSide>>(json,SideJson)??[];
    private static LocalPvpBattle? CastleBattle(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>PvpBattles(db,tx,"kind='castle' AND defender_character=$1 AND state='fighting'",character).FirstOrDefault();
    private static List<LocalPvpBattle> PvpBattles(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object[] args)
    {
        using var c=Cmd(db,tx,"""
            SELECT id,kind,coalesce(rally_id,0),coalesce(attacker_character,0),coalesce(attacker_march,0),target_id,defender_character,defender_march,state,chases,start_ms,start_tick,next_tick_ms,ticks,end_ms,
              pos_x,pos_y,target_x,target_y,atk::text,def::text,atk_pending,def_pending,wall::text,loot::text,report_state,created_ms FROM local_pvp_battles
            """+" WHERE "+where,args);
        using var r=c.ExecuteReader();var list=new List<LocalPvpBattle>();
        while(r.Read())
            list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetString(8),r.GetInt32(9),
                r.GetInt64(10),r.GetInt32(11),r.GetInt64(12),r.GetInt32(13),r.GetInt64(14),r.GetDouble(15),r.GetDouble(16),r.GetDouble(17),r.GetDouble(18),
                Sides(r.GetString(19)),Sides(r.GetString(20)),r.GetDouble(21),r.GetDouble(22),r.IsDBNull(23)?null:r.GetString(23),r.GetString(24),r.GetString(25),r.GetInt64(26)));
        return list;
    }
    public LocalPvpBattle? PvpBattle(long id)=>Read(db=>PvpBattles(db,null,"id=$1",id).SingleOrDefault());
    public IReadOnlyList<LocalPvpBattle> PvpBattlesOf(long marchId)=>Read(db=>PvpBattles(db,null,"attacker_march=$1 OR defender_march=$1 ORDER BY id",marchId));
    public IReadOnlyList<LocalPvpBattle> PvpBattlesAgainst(long targetId)=>Read(db=>PvpBattles(db,null,"target_id=$1 ORDER BY id",targetId));
    private static Dictionary<int,long> Stock(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var stock=new Dictionary<int,long>();
        if(Scalar(db,tx,"SELECT unit_count FROM armies WHERE character_id=$1 AND unit_id=1",character) is long t1 && t1>0)stock[1]=t1;
        // Same stock locations as TakeStock/AddStock (local-troops-v1): 2-4 native table, others local table.
        foreach(var (table,filter) in new[]{("native_training_unit_stock","unit_id BETWEEN 2 AND 4"),("local_troop_stock","unit_id>4")})
        {
            if(Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL",table) is not true)continue;
            using var c=Cmd(db,tx,$"SELECT unit_id,unit_count FROM {table} WHERE character_id=$1 AND unit_count>0 AND {filter}",character);
            using var r=c.ExecuteReader();
            while(r.Read())stock[r.GetInt32(0)]=r.GetInt64(1);
        }
        return stock;
    }

    // ================================================================ local-pvp-v2 (feature/pvp-details, docs/local-rules/pvp.md)
    private long _lastDetailsMs,_lastNewbieMs; // throttles (0 = run at the first call)
    // Advance hook, after AdvancePvpBattles and before the battle reports: finished battles (daily plunder limit, kill points,
    // statistics), "stay after battle", relocation of burnt-out cities (wall 0), newbie shield expiries and war alerts.
    public int AdvancePvpDetails()
    {
        if(Pvp?.Details is not { } d)return 0;
        var n=SettlePvpDetails();
        if(d.StayEnabled)n+=ApplyStays();
        if(d.BuildingRallyEnabled)PushTerritoryIfDirty(); // a destroyed alliance building leaves the territory layer
        var now=NowMs;
        if(now-_lastDetailsMs>=1000 || now<_lastDetailsMs)
        {
            _lastDetailsMs=now;
            if(d.RelocateEnabled)n+=RelocateBurnedOut();
            if(d.AlertsEnabled)n+=RefreshWarAlerts();
        }
        if(d.NewbieEnabled && (now-_lastNewbieMs>=5000 || now<_lastNewbieMs)){_lastNewbieMs=now;n+=NewbieTransitions();}
        return n;
    }

    // ---------------------------------------------------------------- newbie shield expiry pushes
    private void PublishNewbie(long character)
    {
        if(Pvp?.Details is not {NewbieEnabled:true})return;
        Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            PvpGate(db,tx);EnsureCity(db,tx,character,now);
            Exec(db,tx,"UPDATE local_pvp_cities SET newbie_end_ms=$2 WHERE character_id=$1",character,NewbieEnd(db,tx,character,now));
            tx.Commit();return 0;
        });
    }
    // A shown newbie shield that ended (time, City Hall level) is pushed once: ShieldUpdateNtf to the owner, castle revision to viewers.
    public int NewbieTransitions()=>Run(db=>
    {
        using var tx=db.BeginTransaction();var now=NowMs;
        PvpGate(db,tx);
        var rows=new List<(long Character,long End)>();
        using(var c=Cmd(db,tx,"SELECT character_id,newbie_end_ms FROM local_pvp_cities WHERE newbie_end_ms>0 ORDER BY character_id FOR UPDATE"))
        using(var r=c.ExecuteReader())while(r.Read())rows.Add((r.GetInt64(0),r.GetInt64(1)));
        var n=0;
        foreach(var (character,end) in rows)
        {
            var current=NewbieEnd(db,tx,character,now);
            if(current==end)continue;
            Exec(db,tx,"UPDATE local_pvp_cities SET newbie_end_ms=$2,updated_ms=$3 WHERE character_id=$1",character,current,now);
            RawEvent(db,tx,character,0,"shield",now);TouchCastle(db,tx,character);n++;
        }
        tx.Commit();return n;
    });

    // ---------------------------------------------------------------- finished battles: plunder limit, kill points, statistics
    public int SettlePvpDetails()
    {
        if(Pvp?.Details is not { } d)return 0;
        var ids=Read(db=>
        {
            var since=Scalar(db,null,"SELECT value_ms FROM local_pvp_details_meta WHERE key='enabled_since'") as long? ?? long.MaxValue;
            using var c=Cmd(db,null,"""
                SELECT b.id FROM local_pvp_battles b WHERE b.state IN ('won','lost','retreated') AND b.created_ms>=$1
                  AND NOT EXISTS(SELECT 1 FROM local_pvp_details_done x WHERE x.battle_id=b.id) ORDER BY b.id LIMIT 50
                """,since);
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        var n=0;
        foreach(var id in ids)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();var now=NowMs;
                PvpGate(db,tx);
                var b=PvpBattles(db,tx,"id=$1 AND state IN ('won','lost','retreated') FOR UPDATE",id).SingleOrDefault();
                if(b is null || Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_details_done WHERE battle_id=$1)",id) is true){tx.Rollback();return 0;}
                foreach(var c in Characters(b))Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",c);
                var capped=d.PlunderLimitEnabled?CapPlunder(db,tx,b,now):0;
                var kills=d.KillStatsEnabled?ApplyKillStats(db,tx,b,now):0;
                Exec(db,tx,"INSERT INTO local_pvp_details_done(battle_id,capped,kills,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5)",id,capped,kills,d.Revision,now);
                tx.Commit();return 1;
            });
        return n;
    }
    // Largest remainder split of 'total' by weights (no per-key cap).
    private static long[] Split(long[] weights,long total)
    {
        var result=new long[weights.Length];var sum=weights.Sum();
        if(total<=0 || sum<=0)return result;
        var rest=new (int I,double R)[weights.Length];long given=0;
        for(var i=0;i<weights.Length;i++)
        {
            var exact=(double)total*weights[i]/sum;result[i]=(long)Math.Floor(exact);given+=result[i];rest[i]=(i,exact-result[i]);
        }
        foreach(var (i,_) in rest.OrderByDescending(x=>x.R).ThenBy(x=>x.I).Take((int)Math.Min(weights.Length,total-given)))result[i]++;
        return result;
    }
    public static int PlunderDay(long ms)=>(int)(ms/86_400_000); // own rule: UTC calendar day
    // Own rule (local-pvp-v2): each attacker plunders at most pvp.details.plunderLimit.daily (0 = rss_transport_limit SnatchLimit,
    // the value the client shows as plunder limit) per UTC day over all city attacks. A loot above the remaining limit is cut
    // after the battle (largest remainder over the carried resources); the cut part goes back to the defender. Loot already
    // credited (march home in the same step) is taken back from the attacker as far as available.
    private long CapPlunder(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle b,long now)
    {
        if(b.Kind!="castle" || b.State!="won" || b.DefenderCharacter<=0)return 0;
        var loot=JsonNode.Parse(b.LootJson)!.AsArray().Select(n=>(March:n!["march"]!.GetValue<long>(),Res:n["res"]!.GetValue<int>(),Amount:n["amount"]!.GetValue<long>()))
            .Where(l=>l.Amount>0).ToList();
        if(loot.Count==0)return 0;
        var owners=b.Atk.Where(s=>s.Kind=="march").GroupBy(s=>s.March).ToDictionary(g=>g.Key,g=>g.First().Character);
        var day=PlunderDay(b.EndMs);long cut=0;var result=new List<(long March,int Res,long Amount)>();
        foreach(var group in loot.GroupBy(l=>owners.GetValueOrDefault(l.March)).OrderBy(g=>g.Key))
        {
            var items=group.ToList();var total=items.Sum(l=>l.Amount);
            if(group.Key<=0){result.AddRange(items);continue;}
            var used=Scalar(db,tx,"SELECT amount FROM local_pvp_plunder_daily WHERE character_id=$1 AND day=$2 FOR UPDATE",group.Key,day) as long? ?? 0;
            var keep=Math.Min(total,Math.Max(0,P.PlunderDailyLimit-used));
            var kept=keep>=total?items.Select(i=>i.Amount).ToArray():Split(items.Select(i=>i.Amount).ToArray(),keep);
            Exec(db,tx,"""
                INSERT INTO local_pvp_plunder_daily(character_id,day,amount,updated_ms) VALUES($1,$2,$3,$4)
                ON CONFLICT(character_id,day) DO UPDATE SET amount=local_pvp_plunder_daily.amount+EXCLUDED.amount,updated_ms=EXCLUDED.updated_ms
                """,group.Key,day,keep,now);
            for(var i=0;i<items.Count;i++)
            {
                var (march,res,amount)=items[i];var excess=amount-kept[i];
                if(kept[i]>0)result.Add((march,res,kept[i]));
                if(excess<=0)continue;
                cut+=excess;
                var kind=LocalMarchRules.ResourceKind(res);
                Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",b.DefenderCharacter,kind,excess);
                if(Scalar(db,tx,"SELECT credited_ms FROM local_pvp_loot WHERE march_id=$1 AND res_type=$2 FOR UPDATE",march,res) is long)
                    Exec(db,tx,"UPDATE resources SET amount=greatest(0,amount-$3) WHERE character_id=$1 AND kind=$2",group.Key,kind,excess);
                if(kept[i]>0)Exec(db,tx,"UPDATE local_pvp_loot SET amount=$3 WHERE march_id=$1 AND res_type=$2",march,res,kept[i]);
                else Exec(db,tx,"DELETE FROM local_pvp_loot WHERE march_id=$1 AND res_type=$2",march,res);
            }
            if(keep<total)
            {
                RawEvent(db,tx,group.Key,0,"pvp-resources",now);
                Audit(db,tx,group.Key,"local_pvp_plunder_limit",$"battle:{b.Id},day:{day},limit:{P.PlunderDailyLimit},used:{used},loot:{total},kept:{keep}",now);
            }
        }
        if(cut>0)
        {
            Exec(db,tx,"UPDATE local_pvp_battles SET loot=$2::jsonb,updated_ms=$3 WHERE id=$1",b.Id,
                JsonSerializer.Serialize(result.Select(l=>new{march=l.March,res=l.Res,amount=l.Amount})),now);
            RawEvent(db,tx,b.DefenderCharacter,0,"pvp-resources",now);
        }
        return cut;
    }
    public long PlunderedToday(long character)=>Pvp?.Details is null?0:Read(db=>
        Scalar(db,null,"SELECT amount FROM local_pvp_plunder_daily WHERE character_id=$1 AND day=$2",character,PlunderDay(NowMs)) as long? ?? 0);
    public byte[] ResourcesFrame(long character)=>_protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
        {["Res"]=Balances(character).Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.Value}).ToArray()});

    // Own rule (local-pvp-v2): kill = an enemy PLAYER unit that became severely wounded or died in the battle; it is credited to
    // the player participants of the other side in proportion to their starting troops (largest remainder), by training_Training
    // Tier. Kill points = sum over tiers of kills x killStats.perTier (0.2/2/4/10/20, rounded down). Statistics per character:
    // own losses (wounded+dead), own dead, won/lost battles (a retreat counts as a lost attack). NPC units (forts) give no kills.
    private long ApplyKillStats(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpBattle b,long now)
    {
        var kills=new Dictionary<(long Character,int Tier),long>();
        void Credit(List<LocalPvpSide> takers,List<LocalPvpSide> losers)
        {
            var players=takers.Where(s=>s.Kind!="npc" && s.Character>0).ToList();
            if(players.Count==0)return;
            var weights=players.Select(s=>Math.Max(1,s.Start.Values.Sum())).ToArray();
            foreach(var loser in losers.Where(s=>s.Kind!="npc" && s.Character>0))
                foreach(var unit in loser.Wounded.Keys.Union(loser.Dead.Keys).Order())
                {
                    var lost=loser.Wounded.GetValueOrDefault(unit)+loser.Dead.GetValueOrDefault(unit);
                    var split=Split(weights,lost);
                    for(var i=0;i<players.Count;i++)
                        if(split[i]>0){var key=(players[i].Character,P.Tier(unit));kills[key]=kills.GetValueOrDefault(key)+split[i];}
                }
        }
        Credit(b.Atk,b.Def);Credit(b.Def,b.Atk);
        var attackerWon=b.State=="won";
        var stats=new Dictionary<long,(long Lost,long Dead,long Win,long Loss)>();
        void Own(List<LocalPvpSide> sides,bool won)
        {
            foreach(var s in sides.Where(s=>s.Kind!="npc" && s.Character>0))
            {
                var x=stats.GetValueOrDefault(s.Character);
                stats[s.Character]=(x.Lost+s.Wounded.Values.Sum()+s.Dead.Values.Sum(),x.Dead+s.Dead.Values.Sum(),x.Win,x.Loss);
            }
            foreach(var c in sides.Where(s=>s.Kind!="npc" && s.Character>0).Select(s=>s.Character).Distinct())
            {var x=stats[c];stats[c]=won?(x.Lost,x.Dead,x.Win+1,x.Loss):(x.Lost,x.Dead,x.Win,x.Loss+1);}
        }
        Own(b.Atk,attackerWon);Own(b.Def,!attackerWon);
        foreach(var c in stats.Keys.Concat(kills.Keys.Select(k=>k.Character)).Distinct().Order())
        {
            var s=stats.GetValueOrDefault(c);
            long K(int tier)=>kills.GetValueOrDefault((c,tier));
            Exec(db,tx,"""
                INSERT INTO local_pvp_kill_stats(character_id,kill_t1,kill_t2,kill_t3,kill_t4,kill_t5,lost,dead,wins,losses,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11)
                ON CONFLICT(character_id) DO UPDATE SET kill_t1=local_pvp_kill_stats.kill_t1+EXCLUDED.kill_t1,kill_t2=local_pvp_kill_stats.kill_t2+EXCLUDED.kill_t2,
                  kill_t3=local_pvp_kill_stats.kill_t3+EXCLUDED.kill_t3,kill_t4=local_pvp_kill_stats.kill_t4+EXCLUDED.kill_t4,kill_t5=local_pvp_kill_stats.kill_t5+EXCLUDED.kill_t5,
                  lost=local_pvp_kill_stats.lost+EXCLUDED.lost,dead=local_pvp_kill_stats.dead+EXCLUDED.dead,wins=local_pvp_kill_stats.wins+EXCLUDED.wins,
                  losses=local_pvp_kill_stats.losses+EXCLUDED.losses,updated_ms=EXCLUDED.updated_ms
                """,c,K(1),K(2),K(3),K(4),K(5),s.Lost,s.Dead,s.Win,s.Loss,now);
            RawEvent(db,tx,c,0,"kill-stats",now);
            // Shared progress journal (rankings, achievements, events): kill-units per tier, idempotent by source.
            if(P.Details!.KillJournal && Scalar(db,tx,"SELECT to_regclass('local_progress_v1_events') IS NOT NULL") is true)
                for(var tier=1;tier<=5;tier++)
                    if(K(tier)>0)Exec(db,tx,"""
                        INSERT INTO local_progress_v1_events(character_id,kind,sub,amount,source,at_ms,created_ms) VALUES($1,'kill-units',$2,$3,$4,$5,$6)
                        ON CONFLICT(character_id,source) DO NOTHING
                        """,c,tier,K(tier),"pvp-kill:"+Key(b.Id)+":"+tier.ToString(CultureInfo.InvariantCulture),b.EndMs,now);
        }
        return kills.Values.Sum();
    }
    public sealed record LocalPvpKillStats(long[] Kills,long[] Scores,long Score,long Lost,long Dead,long Wins,long Losses)
    {
        public long Kill=>Kills.Sum();
    }
    public LocalPvpKillStats KillStats(long character)
    {
        var none=new LocalPvpKillStats(new long[5],new long[5],0,0,0,0,0);
        if(Pvp?.Details is not { } d)return none;
        return Read(db=>
        {
            using var c=Cmd(db,null,"SELECT kill_t1,kill_t2,kill_t3,kill_t4,kill_t5,lost,dead,wins,losses FROM local_pvp_kill_stats WHERE character_id=$1",character);
            using var r=c.ExecuteReader();
            if(!r.Read())return none;
            var kills=Enumerable.Range(0,5).Select(i=>r.GetInt64(i)).ToArray();
            var scores=kills.Select((k,i)=>(long)Math.Floor(k*d.KillScorePerTier[i])).ToArray();
            return new LocalPvpKillStats(kills,scores,(long)Math.Floor(kills.Select((k,i)=>k*d.KillScorePerTier[i]).Sum()),r.GetInt64(5),r.GetInt64(6),r.GetInt64(7),r.GetInt64(8));
        });
    }

    // ---------------------------------------------------------------- "stay after battle" (IdleStation)
    // Client: the march dialog sends IdleStation=true with 1012 when the "stay after battle" toggle is on (WorldMapHandler
    // IsStayAfterBattleForTarget: NPC squares and runes). Own rule: such a march does not walk home after a battle it survived
    // (won or lost, not retreated/recalled); it stays stationed where it fought and can be sent on (1007) or recalled (1014).
    public void RememberStay(long marchId,IReadOnlyDictionary<string,object?>? request)
    {
        if(Pvp?.Details is not {StayEnabled:true} || request?.GetValueOrDefault("IdleStation") is not true)return;
        Run(db=>{Exec(db,null,"INSERT INTO local_pvp_stay(march_id,created_ms) VALUES($1,$2) ON CONFLICT(march_id) DO NOTHING",marchId,NowMs);return 0;});
    }
    private static readonly string[] HomeReasons=["battle-won","battle-lost","battle-retreated","pvp-won","pvp-lost","pvp-retreated","recall","no-target","target-gone",
        "target-escaped","target-moved","stay","arrive","dispatch","reinforce-refused","reinforce-home"];
    public int ApplyStays()
    {
        var ids=Read(db=>
        {
            using var c=Cmd(db,null,"SELECT s.march_id FROM local_pvp_stay s JOIN local_marches m ON m.id=s.march_id WHERE m.state='returning' AND m.leg>s.applied_leg ORDER BY s.march_id");
            using var r=c.ExecuteReader();var list=new List<long>();while(r.Read())list.Add(r.GetInt64(0));return list;
        });
        var n=0;
        foreach(var id in ids)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();var now=NowMs;
                PvpGate(db,tx);
                var m=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",id).SingleOrDefault();
                if(m is not {State:"returning"}){tx.Rollback();return 0;}
                // applied_leg keeps the last evaluated leg (one evaluation per return leg).
                Exec(db,tx,"UPDATE local_pvp_stay SET applied_leg=$2 WHERE march_id=$1",id,m.Leg);
                var reason=Scalar(db,tx,"SELECT kind FROM local_march_events WHERE march_id=$1 AND character_id=$2 AND kind=ANY($3) ORDER BY id DESC LIMIT 1",id,m.Character,HomeReasons) as string;
                if(reason is not ("battle-won" or "battle-lost" or "pvp-won" or "pvp-lost") || m.Units.Length==0){tx.Commit();return 0;}
                var stay=m with{State="stationed",Purpose="station",ToX=m.FromX,ToY=m.FromY,LegEndMs=m.LegStartMs,TargetId=0};
                Save(db,tx,stay,now);PutObject(db,tx,stay,now);Event(db,tx,stay,"stay",now);
                Audit(db,tx,m.Character,"local_pvp_stay_after_battle",$"march:{m.Id},after:{reason},x:{m.FromX},y:{m.FromY}",now);
                tx.Commit();return 1;
            });
        return n;
    }

    // ---------------------------------------------------------------- wall 0: forced relocation
    // Own rule (local-pvp-v2): a city whose wall durability is 0 (hits and burning) is moved to a random free spot of the map
    // (same search as the random teleport) once no battle is running at it; the wall is restored to its maximum, the burn ends,
    // attacks still marching to it turn home ("target-moved"), a rally still marching against it ends without battle, preparing
    // rallies follow the new position. The owner gets ApiRelocateNtf (TELEPORT_TYPE_SYSTEM 5), viewers the moved castle.
    public int RelocateBurnedOut()
    {
        var now=NowMs;
        var candidates=Read(db=>
        {
            using var c=Cmd(db,null,"SELECT character_id,durability,durability_ms,burn_until_ms FROM local_pvp_cities WHERE durability<=0 OR burn_until_ms>durability_ms ORDER BY character_id");
            using var r=c.ExecuteReader();var list=new List<long>();
            while(r.Read())if(WallAt(r.GetDouble(1),r.GetInt64(2),r.GetInt64(3),now)<=0)list.Add(r.GetInt64(0));
            return list;
        });
        var n=0;
        foreach(var character in candidates)
            n+=Run(db=>
            {
                using var tx=db.BeginTransaction();var at=NowMs;
                PvpGate(db,tx);
                Scalar(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
                if(CurrentDurability(db,tx,character,at)>0 || CastleBattle(db,tx,character) is not null){tx.Rollback();return 0;}
                if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is not { } castle){tx.Rollback();return 0;}
                WorldCastlePlacement.Lock(db,tx);
                var spot=WorldCastlePlacement.FindRandomFree(db,tx,World.Config.Placement,_random,World.Config.RandomAttempts,castle.CharId)??
                    WorldCastlePlacement.FindFree(db,tx,World.Config.Placement,castle.CharId);
                if(spot is not { } to){tx.Rollback();return 0;}
                WorldObjectRegistry.Move(db,tx,castle.CharId,to.X,to.Y);
                foreach(var b in PvpBattles(db,tx,"kind='castle' AND defender_character=$1 AND state='marching' ORDER BY id FOR UPDATE",character))
                {
                    var lead=Marches(db,tx,"m.id=$1 FOR UPDATE OF m",b.AttackerMarch).SingleOrDefault();
                    if(lead is null || !lead.Active){CancelPvp(db,tx,b.Id,at);continue;}
                    if(b.RallyId>0){EndRallyWithoutBattle(db,tx,b.RallyId,lead,at,at,"target-moved");continue;}
                    CancelPvp(db,tx,b.Id,at);
                    var p=Clamp(lead.PositionAt(at));
                    GoHome(db,tx,lead with{Purpose="station"},p.X,p.Y,at,"target-moved");
                }
                Exec(db,tx,"UPDATE local_pvp_rallies SET target_x=$2,target_y=$3,updated_ms=$4 WHERE target_character=$1 AND state='preparing'",character,to.X,to.Y,at);
                Exec(db,tx,"UPDATE local_pvp_cities SET durability=$2,durability_ms=$3,burn_until_ms=0,updated_ms=$3 WHERE character_id=$1",character,P.WallMax(WallLevel(db,tx,character)),at);
                Exec(db,tx,"INSERT INTO local_pvp_relocations(character_id,from_x,from_y,to_x,to_y,reason,rule_revision,created_ms) VALUES($1,$2,$3,$4,$5,'wall-0',$6,$7)",
                    character,castle.X,castle.Y,to.X,to.Y,P.Details!.Revision,at);
                RawEvent(db,tx,character,0,"relocated",at);RawEvent(db,tx,character,0,"wall",at);
                TouchCastle(db,tx,character);
                Audit(db,tx,character,"local_pvp_relocated",$"from:{castle.X},{castle.Y},to:{to.X},{to.Y},reason:wall-0",at);
                tx.Commit();
                _logger?.LogInformation("PvP wall 0: character {Character} relocated from {FromX},{FromY} to {ToX},{ToY} (wall refilled to {Wall})",
                    character,castle.X,castle.Y,to.X,to.Y,P.WallMax(WallLevel(db,null,character)));
                return 1;
            });
        return n;
    }
    public (double FromX,double FromY,double ToX,double ToY)? LastRelocation(long character)=>Pvp?.Details is null?null:Read(db=>
    {
        using var c=Cmd(db,null,"SELECT from_x,from_y,to_x,to_y FROM local_pvp_relocations WHERE character_id=$1 ORDER BY id DESC LIMIT 1",character);
        using var r=c.ExecuteReader();
        return r.Read()?((double,double,double,double)?)(r.GetDouble(0),r.GetDouble(1),r.GetDouble(2),r.GetDouble(3)):null;
    });
    // ApiRelocateNtf {Castle MapCastle, From, Type} (WorldMapHandler.HandleRelocateNtf rebuilds the own castle object from Castle and
    // calls OnCastleRelocated). Own rule: Castle has the shape of a viewed castle (no garrison details), decorated like every castle.
    private byte[] RelocationFrame(long character)
    {
        if(LastRelocation(character) is not { } moved)return [];
        var o=World.Registry.Get(WorldCharIds.Castle(character));if(o is null)return [];
        var snapshot=World.Snapshot(o);
        var castle=new Dictionary<string,object?>
        {
            ["PlayerId"]=o.CharId,
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=o.CharId,["PlayerName"]=snapshot.Name,["TroopId"]=0L,["AppUid"]="",["SkillSystem"]=new Dictionary<string,object?>()},
            ["GuardTower"]=new Dictionary<string,object?>{["HP"]=1000,["HPSpeed"]=0,["Interval"]=1L,["NextUpdateTime"]=0L,["Level"]=1,["TickHP"]=1000},
            ["Troop"]=new Dictionary<string,object?>{["TroopId"]=0L,["PlayerId"]=o.CharId,["PlayerName"]=snapshot.Name,["Heros"]=Array.Empty<object>(),
                ["Units"]=Array.Empty<object>(),["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L},
            ["Durability"]=1000d,["MaxDurability"]=1000d,["HP"]=new Dictionary<string,object?>{["HP"]=1000L,["MaxHP"]=1000L},
            ["Char"]=new Dictionary<string,object?>{["Id"]=o.CharId,["Type"]=3,["Pos"]=Pos(o.X,o.Y),["Radius"]=1f,["Dir"]=Pos(0,1),["AllianceId"]=0L,["CountryId"]=1},
            ["Name"]=snapshot.Name,["TownCenterLevel"]=snapshot.HallLevel,["CityWallLevel"]=snapshot.WallLevel,["Power"]=snapshot.Power,
            ["Civilization"]=snapshot.Civilization,["ShieldEndTime"]=0L
        };
        castle=DecorateCastle(character,castle);
        return _protocol.Frame("ApiRelocateNtf",new Dictionary<string,object?>{["Castle"]=castle,["From"]=Pos(moved.FromX,moved.FromY),["Type"]=5});
    }
}
