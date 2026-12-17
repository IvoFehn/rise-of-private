using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rules local-kvk-combat-v1 (docs/local-rules/kvk-combat.md): holy sites, altars and passes of the Lost Kingdom as rally
// targets (local-pvp-v1 fort machinery), garrison from the original tables (stronghold_Stronghold.BarbarianID x BarbarianNum,
// barbarian_Barbarian + pve_troops), alliance ownership with protection (ProtectLast/InitProtectLast), the stronghold buffs
// (BuffType1..4/BuffValue1..4) for the owner alliance's members and minimal KvK honour points.
public sealed partial class LocalEndgameStore:ILocalStrongholdHooks
{
    public const string CombatRevision="local-kvk-combat-v1";
    private Func<string,Dictionary<string,JsonElement>[]> _table=_=>[];

    private void InitializeCombatSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"ALTER TABLE local_kvk_strongholds ADD COLUMN IF NOT EXISTS owner_alliance bigint NOT NULL DEFAULT 0");
        Exec(db,tx,"ALTER TABLE local_kvk_strongholds ADD COLUMN IF NOT EXISTS occupied_ms bigint NOT NULL DEFAULT 0");
        Exec(db,tx,"ALTER TABLE local_kvk_strongholds ADD COLUMN IF NOT EXISTS protect_until_ms bigint NOT NULL DEFAULT 0");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_captures(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,slot integer NOT NULL,char_id bigint NOT NULL,
             stronghold_id integer NOT NULL,from_alliance bigint NOT NULL,to_alliance bigint NOT NULL,battle_id bigint NOT NULL UNIQUE,created_ms bigint NOT NULL,rule_revision text NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_honor(character_id bigint NOT NULL REFERENCES characters(id),season integer NOT NULL,points bigint NOT NULL CHECK(points>=0),
             updated_ms bigint NOT NULL,PRIMARY KEY(character_id,season))
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_honor_log(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL,season integer NOT NULL,
             points bigint NOT NULL,reason text NOT NULL,source_key text NOT NULL UNIQUE,created_ms bigint NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_honor_claims(character_id bigint NOT NULL REFERENCES characters(id),season integer NOT NULL,task_id integer NOT NULL,
             created_ms bigint NOT NULL,PRIMARY KEY(character_id,season,task_id))
            """);
    }

    public sealed record StrongholdState(int Slot,long CharId,int StrongholdId,long Owner,long OccupiedMs,long ProtectUntilMs);
    private static List<StrongholdState> StrongholdStates(NpgsqlConnection db,NpgsqlTransaction? tx,string where="true",params object[] args)
    {
        var list=new List<StrongholdState>();
        if(Scalar(db,tx,"SELECT to_regclass('local_kvk_strongholds') IS NOT NULL") is not true)return list;
        var lockRows=where.EndsWith(" FOR UPDATE",StringComparison.Ordinal);if(lockRows)where=where[..^" FOR UPDATE".Length];
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT slot,char_id,stronghold_id,owner_alliance,occupied_ms,protect_until_ms FROM local_kvk_strongholds WHERE "+where+" ORDER BY slot"+(lockRows?" FOR UPDATE":""),args);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt64(1),r.GetInt32(2),r.GetInt64(3),r.GetInt64(4),r.GetInt64(5)));
        return list;
    }
    public IReadOnlyList<StrongholdState> StrongholdStates(){using var db=_data.OpenConnection();return StrongholdStates(db,null);}

    // ---- garrison ------------------------------------------------------------------------------
    // Garrison: barbarian_Barbarian[BarbarianID] troops x BarbarianNum. Passes have BarbarianID 0 in the tables: own rule
    // kvk.passGarrison {barbarianId, count} (default row 52 x 3).
    public (int BarbarianId,int Count) Garrison(Dictionary<string,JsonElement> row)
    {
        if(Settings.Kvk.TestStrongholdGarrison is { } test)return test; // explicit test balance (--variant kvk)
        var id=row["BarbarianID"].GetInt32();var n=row["BarbarianNum"].GetInt32();
        if(id>0 && n>0)return(id,n);
        return(Settings.Kvk.PassGarrisonBarbarian,Settings.Kvk.PassGarrisonCount);
    }
    public void EnsureForts(NpgsqlConnection db,NpgsqlTransaction tx,LocalPvpRules pvp,LocalCombatRules combat,long now)
    {
        if(!Settings.Kvk.Enabled || !Settings.Kvk.Combat)return;
        foreach(var s in StrongholdStates(db,tx))
        {
            if(StrongholdRow(s.StrongholdId) is not { } row)continue;
            // local-kingdom-titles-v1: the temple may carry its own explicit test garrison.
            var (barbarian,count)=s.StrongholdId==TempleStrongholdKey && Titles?.TestTempleGarrison is { } tg?tg:Garrison(row);
            var fortRow=LocalPvpRules.BuildFortRow(_table,combat,barbarian)??throw new InvalidDataException("Stronghold garrison row missing: barbarian_Barbarian "+barbarian);
            pvp.AddFortRow(fortRow);
            var units=fortRow.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count)*(long)count);
            var json=JsonSerializer.Serialize(units.ToDictionary(p=>p.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),p=>p.Value));
            var o=WorldObjectRegistry.Get(db,tx,s.CharId);if(o is null)continue;
            if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_pvp_forts WHERE id=$1)",s.CharId) is true)
            {
                // Table changes refresh the maximum; an unoccupied stronghold keeps or regains its full garrison.
                Exec(db,tx,"UPDATE local_pvp_forts SET row_id=$2,max_units=$3::jsonb,units=CASE WHEN $4 THEN units ELSE $3::jsonb END,updated_ms=$5 WHERE id=$1 AND removed_ms IS NULL AND state='alive' AND rally_id IS NULL",
                    s.CharId,fortRow.Id,json,s.Owner>0,now);
                // Map look follows owner/protection (a protection that ran out shows Status 1 = attackable again).
                if(Scalar(db,tx,"SELECT state FROM local_pvp_forts WHERE id=$1 AND removed_ms IS NULL",s.CharId) is string state && state!="fighting")
                {
                    var current=StrongholdPayload(db,tx,s,false,now);
                    if(o.PayloadJson!=WorldObjectRegistry.CanonicalPayload(current))WorldObjectRegistry.UpdatePayload(db,tx,s.CharId,current);
                }
                continue;
            }
            // Strongholds stay for the whole season: expiry far beyond any KvK (own rule).
            Exec(db,tx,"INSERT INTO local_pvp_forts(id,row_id,level,x,y,units,max_units,state,origin,created_ms,expires_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6::jsonb,$6::jsonb,'alive',$7,$8,$9,$8,$10)",
                s.CharId,fortRow.Id,Math.Max(1,row["Level"].GetInt32()),o.X,o.Y,json,LocalMarchService.StrongholdOrigin+s.Slot,now,now+100L*365*86_400_000,CombatRevision);
        }
    }

    // ---- map payload ---------------------------------------------------------------------------
    public string Payload(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,string state,long now)
    {
        var s=StrongholdStates(db,tx,"char_id=$1",fortId).SingleOrDefault()??throw new InvalidDataException("Unknown stronghold "+fortId);
        return StrongholdPayload(db,tx,s,state=="fighting",now);
    }
    private string StrongholdPayload(NpgsqlConnection db,NpgsqlTransaction? tx,StrongholdState s,bool fighting,long now)
    {
        var row=StrongholdRow(s.StrongholdId)!;var o=WorldObjectRegistry.Get(db,tx,s.CharId)!;
        var f=StrongholdFields(row,s.CharId,o.X,o.Y);
        var pass=row["Type"].GetInt32()==10;
        f["IsFighting"]=fighting;
        if(s.Owner>0)
        {
            var ch=(Dictionary<string,object?>)f["Char"]!;ch["AllianceId"]=s.Owner;
            if(AllianceBrief(db,tx,s.Owner) is { } a)ch["Alliance"]=a;
            f["Territory"]=new Dictionary<string,object?>{["OccupyTime"]=s.OccupiedMs,["Radius"]=row["Radius"].GetInt32()};
            // MapPass has neither OccupyTime nor CountryId (an unknown field fails the fan-out: client test kvkcombat-003).
            if(!pass){f["OccupyTime"]=s.OccupiedMs;f["CountryId"]=0;}
        }
        // Protection after a capture (and the initial one if configured): Status Rest until StatusEndTime (ms).
        // local-kvk-season-v1: a Lost Kingdom stronghold that is not open yet rests until its opening time.
        var opens=OpensAt(s,row,now);
        if(s.ProtectUntilMs>now || opens>now){f["Status"]=2;f["StatusEndTime"]=Math.Max(s.ProtectUntilMs,opens);}
        else{f["Status"]=Settings.Kvk.OpenStatus;f["StatusEndTime"]=0L;}
        if(pass && opens>now)f["PassOpenTime"]=opens;
        return JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]=pass?"Passes":"Fortresses",["fields"]=f});
    }
    // MapAlliance of the owner (name, abbreviation, flag) for the map label.
    private static Dictionary<string,object?>? AllianceBrief(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        if(Scalar(db,tx,"SELECT to_regclass('local_alliances') IS NOT NULL") is not true)return null;
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT name,abbr,logo,color FROM local_alliances WHERE id=$1",alliance);
        using var r=c.ExecuteReader();
        if(!r.Read())return null;
        return new(){["Id"]=alliance,["Name"]=r.GetString(0),["Abbr"]=r.GetString(1),["Logo"]=r.IsDBNull(2)?"":r.GetString(2)};
    }

    // ---- rally admission / capture ---------------------------------------------------------------
    // Codes: 289 GsSameAllianceCantAttack (own stronghold), 5027 GsCantAttackWithShield (protection), 9308 KVK4NotOpen (season).
    public int RallyDenial(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,long now)
    {
        var s=StrongholdStates(db,tx,"char_id=$1",fortId).SingleOrDefault();
        if(s is null)return 186;
        // local-kingdom-titles-v1: a home kingdom's temple is open regardless of the KvK season.
        if(!IsTempleSlot(s.Slot) && Season(now) is not {Running:true})return 9308;
        if(s.Owner>0 && s.Owner==alliance)return 289;
        if(s.ProtectUntilMs>now)return 5027;
        if(StrongholdRow(s.StrongholdId) is { } row && OpensAt(s,row,now)>now)return 5027; // local-kvk-season-v1 opening schedule
        if(GateDenial(db,tx,s,alliance,now) is int gate and not 1)return gate;              // local-kvk-season-v1 zones behind gates
        return 1;
    }
    // Opening time (ms) of a Lost Kingdom stronghold in the running season; 0 for temples and without the season core.
    private long OpensAt(StrongholdState s,Dictionary<string,JsonElement> row,long now)=>
        IsTempleSlot(s.Slot) || !SeasonOn || Season(now) is not { } season?0:StrongholdOpenMs(season,row);
    public void Captured(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,IReadOnlyList<long> attackers,long battleId,long now)
    {
        var s=StrongholdStates(db,tx,"char_id=$1 FOR UPDATE",fortId).SingleOrDefault();if(s is null)return;
        var row=StrongholdRow(s.StrongholdId)!;
        var temple=IsTempleSlot(s.Slot);
        var protect=row["ProtectLast"].GetInt64()*1000*Settings.Kvk.ProtectFactor;
        var until=protect>0?now+(long)protect:0;
        Exec(db,tx,"UPDATE local_kvk_strongholds SET owner_alliance=$2,occupied_ms=$3,protect_until_ms=$4 WHERE char_id=$1",fortId,alliance,now,until);
        Exec(db,tx,"INSERT INTO local_kvk_captures(slot,char_id,stronghold_id,from_alliance,to_alliance,battle_id,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT(battle_id) DO NOTHING",
            s.Slot,fortId,s.StrongholdId,s.Owner,alliance,battleId,now,CombatRevision);
        // local-kingdom-titles-v1: the temple makes the capturing alliance's leader king; no KvK honour for it.
        if(temple){if(TempleKingdomOfSlot(s.Slot) is int kingdom)TempleCaptured(db,tx,kingdom,alliance,now);return;}
        foreach(var c in attackers)AddTaskProgress(db,tx,c,"capture",1,now); // local-kvk-season-v1 season task
        PushTerritory(db,tx,now); // local-kvk-season-v1 territory colouring (1136 to every Lost Kingdom player)
        // Honour (own rule): every rally participant earns stronghold Level x honorPerLevel once per battle.
        var points=(long)Math.Max(1,row["Level"].GetInt32())*Settings.Kvk.HonorPerLevel;
        foreach(var c in attackers)AddHonor(db,tx,c,points,"capture:"+s.StrongholdId,"capture:"+battleId+":"+c,now);
    }

    // ---- honour ---------------------------------------------------------------------------------
    public int SeasonNumber(long? now=null)=>Season(now) is { } s?s.Season:0;
    public void AddHonor(NpgsqlConnection db,NpgsqlTransaction tx,long character,long points,string reason,string key,long now)
    {
        if(points<=0)return;
        var season=SeasonNumber(now);
        if(Exec(db,tx,"INSERT INTO local_kvk_honor_log(character_id,season,points,reason,source_key,created_ms) VALUES($1,$2,$3,$4,$5,$6) ON CONFLICT(source_key) DO NOTHING",
            character,season,points,reason,key,now)!=1)return;
        Exec(db,tx,"""
            INSERT INTO local_kvk_honor(character_id,season,points,updated_ms) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id,season) DO UPDATE SET points=local_kvk_honor.points+EXCLUDED.points,updated_ms=EXCLUDED.updated_ms
            """,character,season,points,now);
        // local-kvk-season-v1: KvK coins (item 234) for honour, floor(points x coinsPerHonor), delivered after the transaction.
        if(SeasonOn && (long)Math.Floor(points*SeasonCore!.CoinsPerHonor) is var coins and >0)AddCoins(db,tx,character,coins,"honor","honor:"+key,now);
    }
    public sealed record HonorEntry(long Character,string Name,long Points);
    public IReadOnlyList<HonorEntry> HonorRanking(int limit=100)
    {
        using var db=_data.OpenConnection();var season=SeasonNumber();var list=new List<HonorEntry>();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_honor') IS NOT NULL") is not true)return list;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT h.character_id,c.name,h.points FROM local_kvk_honor h JOIN characters c ON c.id=h.character_id WHERE h.season=$1 ORDER BY h.points DESC,h.character_id LIMIT $2",season,limit);
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt64(2)));
        return list;
    }
    // Barbarian kills in the Lost Kingdom: honor_honor Type 2 (HonorID 100+level, column Solo) of the season schema.
    public long BarbarianHonor(int level)
    {
        var rows=_table("honor_honor").Where(r=>r["Type"].GetInt32()==2 && r["Schema"].GetInt32()==Settings.Kvk.Schema && r["HonorID"].GetInt32()<=100+level)
            .OrderByDescending(r=>r["HonorID"].GetInt32()).ToArray();
        return rows.Length==0?0:rows[0]["Solo"].GetInt64();
    }
    public void OnBarbarianWon(NpgsqlConnection db,NpgsqlTransaction tx,long character,int level,long battleId,long now)
    {
        if(!Settings.Kvk.Combat || Season(now) is not {Running:true} || WorldRealms.KvkRealm(db,tx,character) is null)return;
        AddHonor(db,tx,character,BarbarianHonor(level),"barbarian:"+level,"barbarian:"+battleId,now);
        AddTaskProgress(db,tx,character,"barbarian",1,now); // local-kvk-season-v1 season task
    }
    // Crusader achievements (Kreuzritter-Erfolge, own rule): honour thresholds of the honour event, claim marks the task.
    public static readonly long[] HonorTaskGoals=[1000,3000,6000,10000,20000];
    public IReadOnlySet<int> HonorClaims(long character)
    {
        using var db=_data.OpenConnection();var set=new HashSet<int>();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_honor_claims') IS NOT NULL") is not true)return set;
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT task_id FROM local_kvk_honor_claims WHERE character_id=$1 AND season=$2",character,SeasonNumber());
        using var r=c.ExecuteReader();while(r.Read())set.Add(r.GetInt32(0));
        return set;
    }
    // 1 OK, 8 not reached / unknown task (own mapping); idempotent for an already claimed task.
    public int ClaimHonorTask(long character,int taskId)
    {
        if(taskId<1 || taskId>HonorTaskGoals.Length || Honor(character)<HonorTaskGoals[taskId-1])return 8;
        using var db=_data.OpenConnection();
        Exec(db,null,"INSERT INTO local_kvk_honor_claims(character_id,season,task_id,created_ms) VALUES($1,$2,$3,$4) ON CONFLICT DO NOTHING",character,SeasonNumber(),taskId,NowMs);
        return 1;
    }
    public long Honor(long character){using var db=_data.OpenConnection();return Scalar(db,null,"SELECT points FROM local_kvk_honor WHERE character_id=$1 AND season=$2",character,SeasonNumber()) as long? ?? 0;}

    // ---- client views ---------------------------------------------------------------------------
    public long AllianceOfCharacter(long character)
    {
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT to_regclass('local_alliance_members') IS NOT NULL") is not true)return 0;
        return Scalar(db,null,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) as long? ?? 0;
    }
    // 1131 StrongholdListAck (alliance territory page): strongholds held by the character's alliance.
    public IReadOnlyList<Dictionary<string,object?>> AllianceStrongholds(long character)
    {
        var alliance=AllianceOfCharacter(character);if(alliance<=0)return [];
        using var db=_data.OpenConnection();var list=new List<Dictionary<string,object?>>();
        foreach(var s in StrongholdStates(db,null,"owner_alliance=$1",alliance))
        {
            if(StrongholdRow(s.StrongholdId) is not { } row || WorldObjectRegistry.Get(db,null,s.CharId) is not { } o)continue;
            var info=new Dictionary<string,object?>{["Type"]=row["Type"].GetInt32()==10?5:4,["StrongholdType"]=row["ID"].GetInt32(),["CharId"]=s.CharId,
                ["Pos"]=new Dictionary<string,object?>{["X"]=(float)o.X,["Y"]=(float)o.Y},["Active"]=true,["AllianceId"]=alliance,["CountryId"]=0};
            if(AllianceBrief(db,null,alliance) is { } a)info["Alliance"]=a;
            list.Add(info);
        }
        return list;
    }
    // 1198 limits: stronghold_Stronghold ArmyCntLimit / MarchCntLimit when the table has them.
    public (long TroopLimit,int MarchLimit) StrongholdLimits(long charId)
    {
        using var db=_data.OpenConnection();
        if(StrongholdStates(db,null,"char_id=$1",charId).SingleOrDefault() is not { } s || StrongholdRow(s.StrongholdId) is not { } row)return(0,0);
        static long Num(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
        return(Num(row,"ArmyCntLimit"),(int)Num(row,"MarchCntLimit"));
    }

    // ---- buffs ----------------------------------------------------------------------------------
    // Members of an owning alliance get BuffType1..4/BuffValue1..4 of every owned stronghold (LocalBuffs, source kvk_stronghold).
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        // local-kingdom-titles-v1: title, kingdom buff and king skill buffs (sources temple_title, temple, temple_skill).
        if(TitlesOn)foreach(var t in TitleBuffs(db,tx,character,NowMs))yield return t.Entry;
        if(!Settings.Kvk.Combat || !Settings.Kvk.StrongholdBuffs)yield break;
        if(Scalar(db,tx,"SELECT to_regclass('local_alliance_members') IS NOT NULL") is not true)yield break;
        if(Scalar(db,tx,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) is not long alliance)yield break;
        foreach(var s in StrongholdStates(db,tx,"owner_alliance=$1",alliance))
        {
            if(StrongholdRow(s.StrongholdId) is not { } row)continue;
            for(var i=1;i<=4;i++)
            {
                var type=row[$"BuffType{i}"].GetInt32();var value=row[$"BuffValue{i}"].GetDouble();
                if(type>0 && value!=0)yield return new LocalBuffEntry(type,value,0,0,0,s.CharId){Source="kvk_stronghold"};
            }
        }
    }

    // ---- local-kvk-season-v1: player garrisons (ILocalStrongholdHooks) -------------------------------------------
    // A member of the alliance that holds the stronghold may station troops in it (season core playerGarrison); temples too.
    public int? GarrisonDenial(NpgsqlConnection db,NpgsqlTransaction tx,long fortId,long alliance,long now)
    {
        if(!(SeasonOn && SeasonCore!.PlayerGarrison || TitlesOn))return null;
        var s=StrongholdStates(db,tx,"char_id=$1",fortId).SingleOrDefault();
        if(s is null)return null;
        if(!IsTempleSlot(s.Slot) && !(SeasonOn && SeasonCore!.PlayerGarrison))return null;
        if(alliance<=0)return 153;                    // GsAttackStrongholdNeedAs
        return s.Owner==alliance?1:null;              // a foreign or free stronghold keeps the old refusal (TargetCannotAttack)
    }
    public (long TroopLimit,int MarchLimit) GarrisonLimits(NpgsqlConnection db,NpgsqlTransaction? tx,long fortId)
    {
        if(StrongholdStates(db,tx,"char_id=$1",fortId).SingleOrDefault() is not { } s || StrongholdRow(s.StrongholdId) is not { } row)return(0,0);
        static long Num(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
        return(Num(row,"ArmyCntLimit"),(int)Num(row,"MarchCntLimit"));
    }
    public bool Held(NpgsqlConnection db,NpgsqlTransaction tx,long fortId)=>StrongholdStates(db,tx,"char_id=$1",fortId).SingleOrDefault() is {Owner:>0};
}