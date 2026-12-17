using System.Text.Json;
using Npgsql;

// Own rule local-amber-v1 (docs/local-rules/endgame.md): Heliamber (ResType.IronOre 18) for the Heliamber mines
// 47-50 (IronWorks1-4, buildingfunction_AmberFactory). Mine 50 (IronWorks4, Heliamber Mine (Extra), client gate DyConst
// can_build_green_crystal_ore) is admitted while the character's Heliamber Season Supply card is active (ExtraMineUnlocked,
// own rule local-amber-card-v1 in LocalShopExtras) and, once built, like the other mines. The wallet of both season
// resources is offered to the building stores through LocalLostLandResources.Wallet.
public sealed partial class LocalEndgameStore:ILostLandWallet
{
    public const string AmberRevision="local-amber-v1";
    public const int AmberRes=LocalLostLandResources.Amber;

    public bool AmberActive(long character)=>Settings.Amber.Enabled && Season() is {Running:true} && MyLostLandId(character)!=0;
    private static void InitializeAmberSchema(NpgsqlConnection db,NpgsqlTransaction tx)=>
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_amber_wallet(character_id bigint PRIMARY KEY REFERENCES characters(id),amount bigint NOT NULL CHECK(amount>=0),updated_ms bigint NOT NULL)");
    private static void InitializeSeasonStampSchema(NpgsqlConnection db,NpgsqlTransaction tx)=>
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_lostland_season(character_id bigint PRIMARY KEY REFERENCES characters(id),season_open_ms bigint NOT NULL,updated_ms bigint NOT NULL)");

    public const int ExtraMineType=50;
    // local-amber-card-v1 (LocalShopExtras.AmberMineUnlocked): the Heliamber card is active; null = never unlocked.
    public Func<long,bool>? ExtraMineUnlocked {get;set;}
    public bool Admits(long character,int buildingType)=>buildingType switch
    {
        CrystalFactoryType or CrystalTechType=>CrystalActive(character),
        47 or 48 or 49=>AmberActive(character),
        ExtraMineType=>AmberActive(character) && (HasExtraMine(character) || ExtraMineUnlocked?.Invoke(character)==true),
        _=>false
    };
    // Built (or being built) Heliamber Mine (Extra): upgrades and harvests no longer need the card.
    private bool HasExtraMine(long character)
    {
        using var db=_data.OpenConnection();
        return Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND kind=$2 AND coalesce(state,1)<>4)",character,
            ExtraMineType.ToString(System.Globalization.CultureInfo.InvariantCulture)) is true;
    }
    // Running Heliamber season of the character (local-amber-card-v1 sales window: open and close time), null = none.
    public (long OpenMs,long CloseMs)? AmberSeasonWindow(long character)=>AmberActive(character) && Season() is {Running:true} s?(s.OpenMs,s.CloseMs):null;
    public long Balance(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int resourceType)=>resourceType switch
    {
        CrystalRes=>Settings.Crystal.Enabled?Crystal(db,tx,character):0,
        AmberRes=>Settings.Amber.Enabled?Scalar(db,tx,"SELECT amount FROM local_amber_wallet WHERE character_id=$1",character) as long? ?? 0:0,
        _=>throw new ArgumentOutOfRangeException(nameof(resourceType))
    };
    public void Add(NpgsqlConnection db,NpgsqlTransaction tx,long character,int resourceType,long delta,long now,string reason,object detail)
    {
        if(resourceType==CrystalRes && Settings.Crystal.Enabled){AddCrystal(db,tx,character,delta,now);Op(db,tx,character,reason,detail,now);return;}
        if(resourceType!=AmberRes || !Settings.Amber.Enabled)throw new InvalidOperationException("Season resource "+resourceType+" is off");
        Exec(db,tx,"INSERT INTO local_amber_wallet(character_id,amount,updated_ms) VALUES($1,0,$2) ON CONFLICT DO NOTHING",character,now);
        if(Exec(db,tx,"UPDATE local_amber_wallet SET amount=amount+$2,updated_ms=$3 WHERE character_id=$1 AND amount+$2>=0",character,delta,now)!=1)
            throw new InvalidOperationException("Heliamber balance");
        Exec(db,tx,"INSERT INTO local_crystal_ops(character_id,kind,detail,created_ms,rule_revision) VALUES($1,$2,$3::jsonb,$4,$5)",
            character,reason,JsonSerializer.Serialize(new{Delta=delta,Detail=detail}),now,AmberRevision);
    }
    // ResourceNtf entries: crystal while crystal is active (as CrystalLogin), Heliamber while the mines are admitted.
    public IReadOnlyList<(int Type,long Value)> Balances(long character)
    {
        var list=new List<(int,long)>();
        var crystal=CrystalActive(character);var amber=AmberActive(character);
        if(!crystal && !amber)return list;
        using var db=_data.OpenConnection();
        if(crystal)list.Add((CrystalRes,Crystal(db,null,character)));
        if(amber)list.Add((AmberRes,Balance(db,null,character,AmberRes)));
        return list;
    }

    // Plainly labelled once-only test Heliamber (endgame.amber.testAmberGrant); never a game reward.
    public void GrantTestAmber(long character)
    {
        if(!Settings.Amber.Enabled || Settings.Amber.TestAmberGrant<=0)return;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_crystal_ops WHERE character_id=$1 AND kind='explicit-test-amber')",character) is true)return;
        Add(db,tx,character,AmberRes,Settings.Amber.TestAmberGrant,NowMs,"explicit-test-amber",new{Purpose="explicit-local-amber-test",EarnedReward=false});
        tx.Commit();
    }

    // Season end (crystal: CRYSTAL_TRANSFORM_DESC "Any unused Crystals will be removed after the Lost Kingdom closes",
    // CRYSTAL_FACTORY_NOTICE "... the system will remove all Crystal Mines and reset their levels. Crystal Mines can be built
    // anew next Season."; Heliamber: "Season 1 special resource", own rule by analogy): the unused amounts, the queued crystal
    // mine work and the Crystal Mines are removed once the season they were earned in is over - while no season runs, or once
    // a later season runs (local_lostland_season keeps the season seen last). LocalEndgameWire.SeasonChange runs it before the
    // login replies and before the first season action after a change within a session. Crystal research (44) and the
    // Heliamber mines stay (no client text). beforeMineRemoval runs outside the transaction right before mines are removed
    // (journal imports of their completed jobs).
    public bool SeasonEnd(long character,Action? beforeMineRemoval=null)
    {
        var crystal=Settings.Crystal.Enabled && Settings.CrystalSeasonEndReset;var amber=Settings.Amber.Enabled;
        if(!crystal && !amber || Season() is not { } s)return false;
        using var db=_data.OpenConnection();
        var stamp=Scalar(db,null,"SELECT season_open_ms FROM local_lostland_season WHERE character_id=$1",character) as long?;
        var over=!s.Running || stamp is long seen && seen!=s.OpenMs;
        var stampDue=s.Running && stamp!=s.OpenMs;
        if(!over && !stampDue)return false;
        var crystalLeft=crystal?Crystal(db,null,character):0;
        var work=crystal?Scalar(db,null,"SELECT need_trans::bigint+can_peak FROM local_crystal_factory WHERE character_id=$1",character) as long? ?? 0:0;
        var mines=over && crystal?Mines(db,null,character).Count(m=>m.Bound is null):0;
        var amberLeft=amber?Balance(db,null,character,AmberRes):0;
        if(!stampDue && crystalLeft==0 && work==0 && mines==0 && amberLeft==0)return false;
        if(mines>0)beforeMineRemoval?.Invoke();
        using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        var now=NowMs;var removed=false;
        if(over)
        {
            crystalLeft=crystal?Crystal(db,tx,character):0;amberLeft=amber?Balance(db,tx,character,AmberRes):0;
            if(crystal && (crystalLeft>0 || work>0 || mines>0))
            {
                if(crystalLeft>0)AddCrystal(db,tx,character,-crystalLeft,now);
                Exec(db,tx,"DELETE FROM local_crystal_factory WHERE character_id=$1",character);
                var (removedMines,keptMines)=RemoveCrystalMines(db,tx,character);
                Op(db,tx,character,"season-end",new{RemovedCrystal=crystalLeft,RemovedWork=work,RemovedMines=removedMines,KeptMines=keptMines,
                    SeasonState=s.State,SeasonOpenMs=s.OpenMs,SeenOpenMs=stamp},now);
                removed=true;
            }
            if(amberLeft>0){Add(db,tx,character,AmberRes,-amberLeft,now,"season-end",new{SeasonState=s.State,SeasonOpenMs=s.OpenMs,SeenOpenMs=stamp});removed=true;}
        }
        if(s.Running)Exec(db,tx,"""
            INSERT INTO local_lostland_season(character_id,season_open_ms,updated_ms) VALUES($1,$2,$3)
            ON CONFLICT(character_id) DO UPDATE SET season_open_ms=EXCLUDED.season_open_ms,updated_ms=EXCLUDED.updated_ms
            """,character,s.OpenMs,now);
        tx.Commit();return removed;
    }

    private static readonly string MineKind=CrystalFactoryType.ToString(System.Globalization.CultureInfo.InvariantCulture);
    // Each Crystal Mine goes with its construction/upgrade jobs (dependants first; a new mine may take the same id next season).
    // The deleted rows are returned for the season-end op.
    private static readonly (string Jobs,string Target,string[] Dependants)[] MineJobTables=
    [
        ("native_construction_v231_jobs","construction",["native_construction_v231_outbox","native_construction_v231_power_events","native_construction_v231_quarantine"]),
        ("native_city_upgrade_v286_jobs","city",["native_city_upgrade_v286_outbox","native_city_upgrade_v286_power_events"]),
    ];
    private static List<(string Id,string? Bound)> Mines(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var ids=new List<string>();
        using(var c=new NpgsqlCommand("SELECT id FROM buildings WHERE character_id=$1 AND kind=$2 ORDER BY id",db,tx))
        {
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(MineKind);
            using var r=c.ExecuteReader();while(r.Read())ids.Add(r.GetString(0));
        }
        return ids.Select(id=>(id,LedgerBound(db,tx,character,id))).ToList();
    }
    // Own rule: a mine whose jobs carry item, gem or alliance-help effects stays with its level. Those ledgers replay against
    // the job rows and their notifications (NativeBuildingSpeedups.VerifyCommand, local-speedup-v1, LocalHelpEffects); deleting
    // that history would fail the character's inventory checks.
    private static string? LedgerBound(NpgsqlConnection db,NpgsqlTransaction? tx,long character,string building)
    {
        foreach(var (jobs,target,dependants) in MineJobTables)
        {
            if(!TableExists(db,tx,jobs))continue;
            var ids=$"SELECT id FROM {jobs} WHERE character_id=$1 AND building_id=$2";
            if(TableExists(db,tx,dependants[0]) &&
               Scalar(db,tx,$"SELECT EXISTS(SELECT 1 FROM {dependants[0]} WHERE job_id IN ({ids}) AND kind NOT IN ('begin','complete'))",character,building) is true)
                return dependants[0]+": speedup/help notification";
            if(TableExists(db,tx,"native_item_continuations") && Scalar(db,tx,$"""
                SELECT EXISTS(SELECT 1 FROM native_item_continuations WHERE character_id=$1
                  AND command->'Terms'->>'JobId' IN (SELECT id::text FROM {jobs} WHERE character_id=$1 AND building_id=$2)
                  AND (command->'Terms'->>'Target'=$3 OR $3='city' AND command->>'Kind' IN ($4,$5)))
                """,character,building,target,NativeBuildingSpeedups.UseKind,NativeBuildingSpeedups.CompletionKind) is true)
                return "native_item_continuations: item speedup";
            if(TableExists(db,tx,"local_speedup_v1_events") &&
               Scalar(db,tx,$"SELECT EXISTS(SELECT 1 FROM local_speedup_v1_events WHERE character_id=$1 AND target=$3 AND job_id IN ({ids}))",character,building,target) is true)
                return "local_speedup_v1_events: gem/item speedup or cancel";
        }
        return null;
    }
    private static (List<JsonElement> Removed,List<object> Kept) RemoveCrystalMines(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var removed=new List<JsonElement>();var kept=new List<object>();
        foreach(var (id,bound) in Mines(db,tx,character))
        {
            if(bound is not null){kept.Add(new{Building=id,Reason=bound});continue;}
            var rows=new Dictionary<string,JsonElement>
                {["buildings"]=JsonDocument.Parse((string)Scalar(db,tx,"SELECT row_to_json(b)::text FROM buildings b WHERE character_id=$1 AND id=$2",character,id)!).RootElement.Clone()};
            foreach(var (jobs,_,dependants) in MineJobTables)
            {
                if(!TableExists(db,tx,jobs))continue;
                foreach(var dependant in dependants.Where(t=>TableExists(db,tx,t)))
                    rows[dependant]=Take(db,tx,dependant,$"job_id IN (SELECT id FROM {jobs} WHERE character_id=$1 AND building_id=$2)",character,id);
                rows[jobs]=Take(db,tx,jobs,"character_id=$1 AND building_id=$2",character,id);
            }
            if(Exec(db,tx,"DELETE FROM buildings WHERE character_id=$1 AND id=$2 AND kind=$3",character,id,MineKind)!=1)
                throw new InvalidDataException("Crystal mine changed during the season end");
            removed.Add(JsonSerializer.SerializeToElement(rows));
        }
        return (removed,kept);
    }
    private static bool TableExists(NpgsqlConnection db,NpgsqlTransaction? tx,string table)=>Scalar(db,tx,"SELECT to_regclass($1) IS NOT NULL","public."+table) is true;
    // Deletes the matching rows (table names are constants above) and returns them as one JSON array.
    private static JsonElement Take(NpgsqlConnection db,NpgsqlTransaction tx,string table,string where,params object[] args)=>
        JsonDocument.Parse((string)Scalar(db,tx,$"WITH d AS (DELETE FROM {table} WHERE {where} RETURNING *) SELECT coalesce(json_agg(d),'[]')::text FROM d",args)!).RootElement.Clone();
}
