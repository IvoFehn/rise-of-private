using System.Text.Json;
using Npgsql;
using Rok.Persistence;
using Rok.CityUpgradeV286;

public static class LocalEndgameService{public static LocalEndgameStore? Current{get;set;}}

// Own rules local-endgame-v1 (docs/local-rules/endgame.md): storage and rules of kingdom migration
// (local-migration-v1). Original values have precedence: passport costs from immigration_item,
// City Hall from gdconst IMMIGRATION_HQ_Level (also checked by the client), passport item 136.
public sealed partial class LocalEndgameStore:IDisposable
{
    public const string MigrationRevision="local-migration-v1";
    public const int PassportItem=136; // ItemData.S_ID_SERVER_TELEPORT (ITM_TELEPORT_5)
    private readonly NpgsqlDataSource _data;
    public LocalEndgameSettings Settings {get;}
    private readonly (long Lo,long Hi,int Score)[] _passCosts;
    private readonly Func<long,long,long> _power;
    private readonly Rok.CityUpgradeV286.CityUpgradeStore? _cities;
    public WorldPlacementRules Placement {get;}
    public int HallLimit {get;}
    public TimeProvider Time {get;set;}=TimeProvider.System;
    public long NowMs=>Time.GetUtcNow().ToUnixTimeMilliseconds();

    public LocalEndgameStore(string connection,LocalEndgameSettings settings,Func<string,Dictionary<string,JsonElement>[]> table,
        Func<long,long,long> power,Rok.CityUpgradeV286.CityUpgradeStore? cities,WorldPlacementRules placement)
    {
        var c=new NpgsqlConnectionStringBuilder(connection);
        if(c.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(c.Password))throw new ArgumentException("Authenticated loopback endgame storage required");
        _data=NpgsqlDataSource.Create(c.ToString());
        Settings=settings;_power=power;_cities=cities;Placement=placement;
        _passCosts=table("immigration_item").Select(r=>(r["Power_D"].GetInt64(),r["Power_U"].GetInt64(),r["Score"].GetInt32())).OrderBy(r=>r.Item1).ToArray();
        if(_passCosts.Length==0)throw new InvalidDataException("Original immigration_item rows required");
        var hq=table("gdconst_const").FirstOrDefault(r=>r.TryGetValue("Key",out var k) && k.GetString()=="IMMIGRATION_HQ_Level");
        HallLimit=Math.Max(settings.Migration.MinCityHall,hq is not null && hq.TryGetValue("Value",out var v)?ConstInt(v):16);
        _table=table;
        InitializeKvk(table);
        InitializeCrystal(table);
        InitializeStorage(table);
    }
    private static int ConstInt(JsonElement v)=>v.ValueKind==JsonValueKind.Number?v.GetInt32():int.Parse(v.GetString()??"0",System.Globalization.CultureInfo.InvariantCulture);
    public void Dispose()=>_data.Dispose();
    public NpgsqlConnection Open()=>_data.OpenConnection();

    public void Initialize()
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT pg_advisory_xact_lock(726522102)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_endgame_migrations(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
             account_id bigint NOT NULL REFERENCES accounts(id),
             character_id bigint NOT NULL REFERENCES characters(id),
             operation_key text NOT NULL UNIQUE,
             from_home integer NOT NULL,to_home integer NOT NULL,
             item_id integer NOT NULL,item_count integer NOT NULL CHECK(item_count>=0),
             power bigint NOT NULL,
             from_x double precision NOT NULL,from_y double precision NOT NULL,
             to_x double precision NOT NULL,to_y double precision NOT NULL,
             created_ms bigint NOT NULL,rule_revision text NOT NULL)
            """);
        InitializeKvkSchema(db,tx);
        InitializeCrystalSchema(db,tx);
        if(Settings.Amber.Enabled)InitializeAmberSchema(db,tx);
        if(Settings.Amber.Enabled || Settings.Crystal.Enabled)InitializeSeasonStampSchema(db,tx);
        tx.Commit();
    }

    // ---- migration -------------------------------------------------------------------------
    // Passports by power: immigration_item rows Power_D <= power <= Power_U -> Score
    // (client CalNeedTeleportCard falls back to 1024 when no row matches).
    public int PassportsFor(long power)
    {
        if(Settings.Migration.PassCosts.Length>0)
        {
            var i=0;while(i<Settings.Migration.PassPowerSteps.Length && power>Settings.Migration.PassPowerSteps[i])i++;
            return Settings.Migration.PassCosts[i];
        }
        foreach(var (lo,hi,score) in _passCosts)if(power>=lo && power<=hi)return score;
        return power<_passCosts[0].Lo?_passCosts[0].Score:1024;
    }
    public long Power(long account,long character){try{return _power(account,character);}catch(Exception e) when(e is not OperationCanceledException){return 0;}}
    public long CooldownEndMs(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Settings.Migration.CooldownSeconds<=0)return 0;
        return Scalar(db,tx,"SELECT max(created_ms) FROM local_endgame_migrations WHERE character_id=$1",character) is long last
            ?last+Settings.Migration.CooldownSeconds*1000L:0;
    }
    public sealed record MigrationInfo(int Home,int Realm,long Power,int Passports,long OwnedPassports,long CooldownEndMs,int Hall);
    public MigrationInfo Info(long account,long character)
    {
        using var db=_data.OpenConnection();
        var power=Power(account,character);
        var owned=Scalar(db,null,"SELECT to_regclass('native_item_state') IS NOT NULL") is true
            ?Scalar(db,null,"SELECT item_count FROM native_item_state WHERE character_id=$1 AND item_id=$2 AND expire_raw IS NULL",character,PassportItem) as long? ?? 0:0;
        return new(WorldRealms.Home(db,null,character),WorldRealms.Of(db,null,character),power,
            Settings.Migration.UsePassports?PassportsFor(power):0,owned,CooldownEndMs(db,null,character),Hall(db,null,character));
    }
    public static int Hall(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='city_hall'",character) is int h?h:1;
    public static bool InAlliance(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        Scalar(db,tx,"SELECT to_regclass('local_alliance_members') IS NOT NULL") is true &&
        Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_alliance_members WHERE character_id=$1)",character) is true;

    // Error codes: .ErrorCode of the client (GsImmigrate*, GsKRelocate*).
    public int MigrationDenial(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,int target,long now,out int passports)
    {
        passports=0;
        var m=Settings.Migration;
        if(!m.Enabled)return 8;
        var server=Settings.Server(target);
        if(server is null || !server.MigrationTarget || server.LostKingdom)return 335;        // GsKRelocateServerErr
        if(WorldRealms.KvkRealm(db,tx,character) is not null)return 379;                     // GsImmigrateLostLandOpen
        if(WorldRealms.Home(db,tx,character)==target)return 377;                             // GsImmigrateSameServer
        if(Hall(db,tx,character)<HallLimit)return 371;                                       // GsImmigrateTownCenterLevelLimit
        var power=Power(account,character);
        if(m.MaxPower>0 && power>m.MaxPower)return 373;                                       // GsImmigratePowerLimit
        if(CooldownEndMs(db,tx,character)>now)return 370;                                    // GsImmigrateCD
        if(m.RequireNoAlliance && InAlliance(db,tx,character))return 343;                    // GsKRelocateHaveAlliance
        if(m.RequireTroopsHome && LocalEndgameRealms.TroopsOutside(db,tx,character))return 378; // GsKRelocateCantHaveTroop
        if(m.RequireTroopsHome && LocalEndgameRealms.ScoutsOutside(db,tx,character))return 294; // GsMapRelocateHaveScout
        passports=m.UsePassports?PassportsFor(power):0;
        return 1;
    }

    public LocalMigrationItemResult Migrate(long account,long character,int target,string key)
    {
        if(_cities is null)throw new InvalidOperationException("Migration needs the city store");
        var passports=0;
        return _cities.MigrateWithPasses(account,character,PassportItem,key,
            (db,tx,now)=>{var code=MigrationDenial(db,tx,account,character,target,now,out passports);return code;},
            (db,tx,now)=>Apply(db,tx,account,character,target,passports,key,now),()=>passports);
    }
    private LocalMigrationTerms Apply(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,int target,int passports,string key,long now)
    {
        var from=WorldRealms.Home(db,tx,character);
        var old=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character));
        WorldRealms.SetHome(db,tx,character,target,MigrationRevision);
        var moved=LocalEndgameRealms.MoveCastle(db,tx,character,target,Placement,Settings.Migration.RandomPosition?Random.Shared:null);
        var removed=Settings.Migration.RemoveUnprotectedResources?RemoveUnprotected(db,tx,character):new Dictionary<string,long>();
        var terms=new LocalMigrationTerms(from,target,PassportItem,passports,old?.X??moved.X,old?.Y??moved.Y,moved.X,moved.Y,MigrationRevision);
        Exec(db,tx,"""
            INSERT INTO local_endgame_migrations(account_id,character_id,operation_key,from_home,to_home,item_id,item_count,power,from_x,from_y,to_x,to_y,created_ms,rule_revision)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14)
            """,account,character,key,from,target,PassportItem,passports,Power(account,character),terms.FromX,terms.FromY,terms.ToX,terms.ToY,now,MigrationRevision);
        Exec(db,tx,"INSERT INTO actions(character_id,kind,detail) VALUES($1,'local_endgame_migration',$2)",character,JsonSerializer.Serialize(new{Terms=terms,RemovedResources=removed}));
        return terms;
    }

    // Client contract (UIObjectMigrateResourcesDeletePage proto 1, CityBuildHandler protos 202/203): kept per resource =
    // buildingfunction_storage <Res>Cnt of the storehouse level (type 15) + floor(Cnt * buff 7000); only the resources of
    // the current age are checked: n = max(2, min(4, age + 1)) of Food, Wood, Stone, Gold (age = citysize_CitySize.Age).
    // Columns: CityBuildFunction proto 6 prefixes "New" when IsStorageGrayValue = SwitchFunctionMgr.IsSwitchOn("improvedstorage");
    // IsSwitchOn (proto 1) is true for a switch that was never sent (nil) or equals 1 -> the client uses New*Cnt
    // (client test endgame-015: storehouse 11, gold kept 560.0K = NewCoinCnt; CoinCnt would be 350K).
    private Dictionary<int,long[]> _storage=new();
    private (int Level,int Age)[] _ages=[];
    private void InitializeStorage(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        _storage=table("buildingfunction_storage").ToDictionary(r=>r["Level"].GetInt32(),
            r=>new[]{r["NewFoodCnt"].GetInt64(),r["NewWoodCnt"].GetInt64(),r["NewStoneCnt"].GetInt64(),r["NewCoinCnt"].GetInt64()});
        _ages=table("citysize_CitySize").Select(r=>(r["Level"].GetInt32(),r["Age"].GetInt32())).OrderBy(a=>a.Item1).ToArray();
    }
    public static readonly string[] ProtectedKinds=["food","wood","stone","gold"];
    public long[] ProtectedResources(NpgsqlConnection db,NpgsqlTransaction? tx,long character,out int kinds)
    {
        var hall=Hall(db,tx,character);
        var age=_ages.Where(a=>a.Level<=hall).Select(a=>a.Age).DefaultIfEmpty(1).Last();
        kinds=Math.Max(2,Math.Min(4,age+1));
        var level=Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind='15' AND coalesce(state,1) IN (1,2)",character) is int l?l:0;
        var cnt=level>0 && _storage.TryGetValue(level,out var v)?v:[0L,0L,0L,0L];
        var buff=0d;
        try{buff=LocalBuffs.Current?.GetBuff(db,tx,character,LocalBuffTypes.StorehouseCapacity)??0;}catch(Exception e) when(e is NpgsqlException or InvalidDataException){}
        return cnt.Select(c=>c+(long)Math.Floor(c*buff)).ToArray();
    }
    private Dictionary<string,long> RemoveUnprotected(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        var keep=ProtectedResources(db,tx,character,out var kinds);var removed=new Dictionary<string,long>();
        for(var i=0;i<kinds;i++)
        {
            var amount=Scalar(db,tx,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2 FOR UPDATE",character,ProtectedKinds[i]) as long? ?? 0;
            if(amount<=keep[i])continue;
            Exec(db,tx,"UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,ProtectedKinds[i],keep[i]);
            removed[ProtectedKinds[i]]=amount-keep[i];
        }
        return removed;
    }

    public void GrantTestPassports(long account,long character)
    {
        if(_cities is null || Settings.Migration.TestPassGrant<=0)return;
        _cities.GrantMigrationTestPasses(account,character,PassportItem,Settings.Migration.TestPassGrant,Guid.NewGuid().ToString("N"));
    }

    // ---- realms ----------------------------------------------------------------------------
    public (int Realm,int Home) RealmOf(long character)
    {
        using var db=_data.OpenConnection();
        return(WorldRealms.Of(db,null,character),WorldRealms.Home(db,null,character));
    }
    private NativeRoleServer? _role;
    public NativeRoleServer RoleServer {get=>_role??=NativeRoleServer.Load();set=>_role=value;}
    public object[] DirectoryRecords()=>RoleServer.DirectoryRecords().Cast<object>().ToArray();

    // ---- helpers ---------------------------------------------------------------------------
    internal static object? Scalar(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)=>WorldObjectRegistry.Scalar(db,tx,sql,args);
    internal static int Exec(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object?[] args)=>WorldObjectRegistry.Exec(db,tx,sql,args);
}
