using Microsoft.Data.Sqlite;

public sealed partial class LocalStore : INativeGameStore
{
    public long PlayerId=>1;
    public string AppUid=>"1";
    private readonly string _connectionString;
    private readonly TimeProvider _clock;

    public LocalStore(string path, TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS accounts (
                id TEXT PRIMARY KEY,
                nickname TEXT NOT NULL UNIQUE COLLATE NOCASE,
                food INTEGER NOT NULL,
                stone INTEGER NOT NULL,
                gathered INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS buildings (
                account_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                level INTEGER NOT NULL,
                PRIMARY KEY (account_id, kind),
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS actions (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                account_id TEXT NOT NULL,
                kind TEXT NOT NULL,
                detail TEXT NOT NULL,
                created_utc TEXT NOT NULL,
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_resources (
                account_id TEXT PRIMARY KEY,
                wood INTEGER NOT NULL,
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_values (
                account_id TEXT NOT NULL,
                key TEXT NOT NULL,
                value TEXT NOT NULL,
                PRIMARY KEY (account_id, key),
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_armies (
                account_id TEXT PRIMARY KEY,
                hero_id INTEGER NOT NULL,
                hero_level INTEGER NOT NULL,
                skill_id INTEGER NOT NULL,
                unit_id INTEGER NOT NULL,
                unit_count INTEGER NOT NULL CHECK (unit_count >= 0),
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_farms (
                account_id TEXT PRIMARY KEY,
                pos_x INTEGER NOT NULL,
                pos_y INTEGER NOT NULL,
                build_end_ms INTEGER NOT NULL,
                production_numerator INTEGER NOT NULL DEFAULT 0 CHECK (production_numerator >= 0),
                updated_ms INTEGER NOT NULL,
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_starter_buildings (
                account_id TEXT NOT NULL,
                id TEXT NOT NULL,
                type INTEGER NOT NULL,
                level INTEGER NOT NULL,
                pos_x INTEGER NOT NULL,
                pos_y INTEGER NOT NULL,
                state INTEGER NOT NULL,
                PRIMARY KEY (account_id, id),
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            CREATE TABLE IF NOT EXISTS native_world_marches (
                account_id TEXT PRIMARY KEY,
                march_id INTEGER NOT NULL,
                unit_count INTEGER NOT NULL CHECK(unit_count >= 8),
                start_x REAL NOT NULL, start_y REAL NOT NULL,
                dst_x REAL NOT NULL, dst_y REAL NOT NULL,
                started_ms INTEGER NOT NULL, arrived_ms INTEGER NOT NULL,
                collected_ms INTEGER NOT NULL, returned_ms INTEGER NOT NULL,
                completed INTEGER NOT NULL DEFAULT 0 CHECK(completed IN (0,1)),
                FOREIGN KEY (account_id) REFERENCES accounts(id)
            );
            """;
        command.ExecuteNonQuery();
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(_connectionString);
        db.Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON;";
        command.ExecuteNonQuery();
        return db;
    }

    public CityState Login(string nickname)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT OR IGNORE INTO accounts(id, nickname, food, stone)
            VALUES ($id, $nickname, 500, 100);
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$nickname", nickname);
        command.ExecuteNonQuery();
        command.CommandText = """
            INSERT OR IGNORE INTO buildings(account_id, kind, level)
            SELECT id, 'city_hall', 1 FROM accounts WHERE nickname = $nickname;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();

        command.Transaction = null;
        command.CommandText = "SELECT id FROM accounts WHERE nickname = $nickname;";
        return City(command.ExecuteScalar() as string ?? throw new InvalidOperationException("Login failed"))!;
    }

    // Read-only lookup for the legacy native HTTP role directory. It must not
    // create/seed a character as a side effect of querying the account roster.
    public CityState? FindNativeCity(string nickname)
    {
        using var db = Open(); using var command = db.CreateCommand();
        command.CommandText = "SELECT id FROM accounts WHERE nickname=$nickname";
        command.Parameters.AddWithValue("$nickname", nickname);
        return command.ExecuteScalar() is string id ? City(id) : null;
    }

    public CityState? City(string accountId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT a.nickname, a.food, a.stone, a.gathered, b.level, COALESCE(n.wood, 0)
            FROM accounts a JOIN buildings b ON b.account_id = a.id AND b.kind = 'city_hall'
            LEFT JOIN native_resources n ON n.account_id = a.id
            WHERE a.id = $id;
            """;
        command.Parameters.AddWithValue("$id", accountId);
        using var reader = command.ExecuteReader();
        return reader.Read() ? new CityState(accountId, reader.GetString(0), reader.GetInt32(1),
            reader.GetInt32(2), reader.GetInt32(3), reader.GetInt32(4), reader.GetInt32(5)) : null;
    }

    // One-time local native test-account seed. Existing city levels and balances
    // are preserved, and the additional test resources are recorded durably.
    public CityState LoginNative(string nickname)
    {
        var city = Login(nickname);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.Parameters.AddWithValue("$id", city.AccountId);
        command.CommandText = "INSERT OR IGNORE INTO native_resources(account_id, wood) VALUES ($id, 10000);";
        if (command.ExecuteNonQuery() == 1)
        {
            command.CommandText = "UPDATE accounts SET food = food + 10000 WHERE id = $id;";
            command.ExecuteNonQuery();
            RecordAction(command, "native_test_seed", "food:+10000,wood:+10000");
        }
        // The Roman starter Hero14/Skill33 and T1 infantry Unit1 are taken
        // from this client's shipped configuration. Count100 is local test data.
        command.CommandText = """
            INSERT OR IGNORE INTO native_armies
            (account_id, hero_id, hero_level, skill_id, unit_id, unit_count)
            VALUES ($id, 14, 1, 33, 1, 100);
            """;
        if (command.ExecuteNonQuery() == 1)
            RecordAction(command, "native_army_seed", "hero:14,skill:33,unit:1,count:100");
        // tutorial_config_v1 step29 SELECT_BUILDING BARRACKS requires an
        // existing idle building, not a construction task. This starter gift
        // is recorded once, alongside the army, with durable position/state.
        command.CommandText = """
            INSERT OR IGNORE INTO native_starter_buildings
            (account_id, id, type, level, pos_x, pos_y, state)
            VALUES ($id, 'local-barracks-1', 9, 1, 10, 10, 1);
            """;
        if (command.ExecuteNonQuery() == 1)
            RecordAction(command, "native_barracks_seed", "id:local-barracks-1,type:9,level:1,pos:10,10,state:1");
        // CityWall is a special perimeter: original logic/local transforms
        // keep its base at0,0; GetGameObjectCenterPos uses the prefab collider.
        command.CommandText = """
            INSERT OR IGNORE INTO native_starter_buildings
            (account_id, id, type, level, pos_x, pos_y, state)
            VALUES ($id, 'local-city-wall', 6, 1, 0, 0, 1);
            """;
        if (command.ExecuteNonQuery() == 1)
            RecordAction(command, "native_wall_seed", "id:local-city-wall,type:6,level:1,pos:0,0,state:1");
        transaction.Commit();
        return City(city.AccountId)!;
    }

    public NativeArmy Army(string accountId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT hero_id, hero_level, skill_id, unit_id, unit_count FROM native_armies WHERE account_id = $id;";
        command.Parameters.AddWithValue("$id", accountId);
        using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Native army has not been initialized");
        return new NativeArmy(reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2),
            reader.GetInt32(3), reader.GetInt64(4));
    }

    public object[] StarterBuildings(string accountId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT id, type, level, pos_x, pos_y, state FROM native_starter_buildings WHERE account_id=$id ORDER BY id;";
        command.Parameters.AddWithValue("$id", accountId);
        using var reader = command.ExecuteReader();
        var buildings = new List<object>();
        while (reader.Read())
            buildings.Add(new Dictionary<string, object?>
            {
                ["Id"] = reader.GetString(0), ["Type"] = reader.GetInt32(1), ["Level"] = reader.GetInt32(2),
                ["Pos"] = new Dictionary<string, object?> { ["X"] = reader.GetInt32(3), ["Y"] = reader.GetInt32(4) },
                ["State"] = reader.GetInt32(5)
            });
        return buildings.ToArray();
    }

    public ActionResult UpgradeCityHall(string accountId) => UpgradeCityHall(accountId, false);

    public bool SaveTutorialState(string accountId, string value)
    {
        if (value.Length > 16384) return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(value);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
        }
        catch (System.Text.Json.JsonException) { return false; }
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO native_values(account_id, key, value) VALUES ($id, 'FTE_STATE', $value)
            ON CONFLICT(account_id, key) DO UPDATE SET value = excluded.value;
            """;
        command.Parameters.AddWithValue("$id", accountId);
        command.Parameters.AddWithValue("$value", value);
        command.ExecuteNonQuery();
        RecordAction(command, "tutorial_save", "FTE_STATE");
        transaction.Commit();
        return true;
    }

    public string TutorialState(string accountId)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT value FROM native_values WHERE account_id = $id AND key = 'FTE_STATE';";
        command.Parameters.AddWithValue("$id", accountId);
        return command.ExecuteScalar() as string ?? "";
    }

    public void SeedWorldSandbox()
    {
        // Separate server-owned fixture, never an overwrite of LocalTester.
        // It tests normal map mechanics independently of the unfinished intro.
        var city = LoginNative("LocalWorldTester");
        using var db = Open();
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", city.AccountId);
        cmd.CommandText = """
            INSERT OR IGNORE INTO native_values(account_id,key,value)
            VALUES($id,'FTE_STATE','{"tutorialVersion":"v1","justFinishStepIndex":0,"finishTutorial":true,"saveDocVersion":1}');
            """;
        if (cmd.ExecuteNonQuery() == 1)
            RecordAction(cmd, "world_sandbox_profile_seed", "prepared_server_fixture:tutorial_complete");
        tx.Commit();
    }

    public ActionResult UpgradeNativeCityHall(string accountId) => UpgradeCityHall(accountId, true);

    private ActionResult UpgradeCityHall(string accountId, bool native)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT a.food, a.stone, b.level, COALESCE(n.wood, 0) FROM accounts a
            JOIN buildings b ON b.account_id = a.id AND b.kind = 'city_hall'
            LEFT JOIN native_resources n ON n.account_id = a.id
            WHERE a.id = $id;
            """;
        command.Parameters.AddWithValue("$id", accountId);
        int food, stone, level, wood;
        using (var reader = command.ExecuteReader())
        {
            if (!reader.Read()) return new ActionResult(false, "account_not_found", null);
            food = reader.GetInt32(0);
            stone = reader.GetInt32(1);
            level = reader.GetInt32(2);
            wood = reader.GetInt32(3);
        }
        // Native first upgrade matches the original level-2 UI/configuration.
        // Further native levels await verified prerequisites and costs.
        if (native && level != 1) return new ActionResult(false, "native_level_not_supported", null);
        var foodCost = native ? 3500 : level * 100;
        var stoneCost = native ? 0 : level * 30;
        var woodCost = native ? 3500 : 0;
        if (food < foodCost || stone < stoneCost || wood < woodCost)
            return new ActionResult(false, "not_enough_resources", null);

        command.CommandText = "UPDATE accounts SET food = food - $food, stone = stone - $stone WHERE id = $id;";
        command.Parameters.AddWithValue("$food", foodCost);
        command.Parameters.AddWithValue("$stone", stoneCost);
        command.ExecuteNonQuery();
        if (native)
        {
            command.CommandText = "UPDATE native_resources SET wood = wood - $wood WHERE account_id = $id;";
            command.Parameters.AddWithValue("$wood", woodCost);
            command.ExecuteNonQuery();
        }
        command.CommandText = "UPDATE buildings SET level = level + 1 WHERE account_id = $id AND kind = 'city_hall';";
        command.ExecuteNonQuery();
        RecordAction(command, "upgrade", $"city_hall:{level + 1}");
        transaction.Commit();
        return new ActionResult(true, "city_hall_upgraded", City(accountId));
    }

    public ActionResult Gather(string accountId, string nodeId)
    {
        if (nodeId != "field-1") return new ActionResult(false, "node_not_found", null);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE accounts SET food = food + 50, gathered = gathered + 1 WHERE id = $id;";
        command.Parameters.AddWithValue("$id", accountId);
        if (command.ExecuteNonQuery() != 1) return new ActionResult(false, "account_not_found", null);
        RecordAction(command, "gather", nodeId);
        transaction.Commit();
        return new ActionResult(true, "food_gathered", City(accountId));
    }

    private static void RecordAction(SqliteCommand command, string kind, string detail)
    {
        command.CommandText = """
            INSERT INTO actions(account_id, kind, detail, created_utc)
            VALUES ($id, $kind, $detail, $time);
            """;
        command.Parameters.AddWithValue("$kind", kind);
        command.Parameters.AddWithValue("$detail", detail);
        command.Parameters.AddWithValue("$time", DateTimeOffset.UtcNow.ToString("O"));
        command.ExecuteNonQuery();
        command.Parameters.RemoveAt("$kind");
        command.Parameters.RemoveAt("$detail");
        command.Parameters.RemoveAt("$time");
    }
}

public sealed record CityState(string AccountId, string Nickname, int Food, int Stone, int Gathered, int CityHallLevel, int Wood = 0);
public sealed record ActionResult(bool Success, string Code, CityState? City);
public sealed record NativeArmy(int HeroId, int HeroLevel, int SkillId, int UnitId, long UnitCount);
public sealed record LoginRequest(string Nickname);
