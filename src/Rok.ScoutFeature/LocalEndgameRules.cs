using System.Text.Json;

// Own rules local-endgame-v1 (docs/local-rules/endgame.md): realms (second local kingdom,
// Lost Kingdom instance), kingdom migration, crystal technology and a minimal KvK. Section
// "endgame" of config/local-game-rules.json, only via ROK_LOCAL_GAME_RULES. Absent or
// enabled=false: no realm column, no new tables, every endgame API keeps the old dispatcher reply.
public sealed record LocalRealmServer(int Id,string Name,string MapType,bool MigrationTarget,bool LostKingdom);

public sealed record LocalMigrationSettings(bool Enabled,int MinCityHall,long MaxPower,bool UsePassports,int[] PassCosts,long[] PassPowerSteps,
    int CooldownSeconds,bool RequireNoAlliance,bool RequireTroopsHome,int TestPassGrant)
{
    // SwitchFunctionNtf keys turned on at login (V2 kingdom list); [] = none sent.
    public string[] ClientSwitches {get;init;}=["relocate_version_time","relocate_v2_version_time"];
    // Client rule text: resources above the storehouse protection are lost, the city lands on a random spot.
    public bool RemoveUnprotectedResources {get;init;}=true;
    public bool RandomPosition {get;init;}=true;
}

public sealed record LocalCrystalSettings(bool Enabled,string Unlock,int MinCityHall,long TestCrystalGrant)
{
    // Explicit test aid (like alliance technique.testDurationFactor): research time = CostTime x factor, at least 1 s.
    public double TestDurationFactor {get;init;}=1.0;
    // Own rule local-crystal-v1: gem completion (263 Seckill / 267) priced with local-seckill-v1 (autobuy_Building time rows).
    public bool Seckill {get;init;}=true;
}

// Own rule local-amber-v1: Heliamber mines (building types 47-49, IronWorks1-3) and their resource (ResType.IronOre 18)
// while the character's Lost Kingdom season runs; the season carries the client mod "arena_pve" (LostLandHandler.IsModOpen).
public sealed record LocalAmberSettings(bool Enabled,long TestAmberGrant=0,bool Trials=false); // Trials: local-amber-trials-v1 (Daybreak Trials)

public sealed record LocalKvkStronghold(int Type,double X,double Y);
public sealed record LocalKvkSettings(bool Enabled,int LostKingdomId,string Schedule,long AnchorUnixSeconds,int PrepareHours,int OpenHours,int RepeatHours,
    int MinCityHall,bool ReturnAtEnd,int[] Participants)
{
    public int Season {get;init;}=1;
    public int Mode {get;init;}=2;      // .LLMapMode LL1
    public int Schema {get;init;}=401;  // LostLandInfo.Schema (stronghold_Stronghold rows)
    public string MapName {get;init;}="LostLand_Map_1_2_v2";
    public LocalKvkStronghold[] Strongholds {get;init;}=[];
    public bool PassesOpen {get;init;}=true;
    public bool PreviewEvent {get;init;}=true;
    // local-world-terrain-v1: land points of the Lost Kingdom map (scripts/extract-map-land-points.py); null = ring search.
    public string? LandPointsFile {get;init;}
    // local-kvk-combat-v1 (docs/local-rules/kvk-combat.md)
    public bool Combat {get;init;}=true;
    public int PassGarrisonBarbarian {get;init;}=52;
    public int PassGarrisonCount {get;init;}=3;
    public int OpenStatus {get;init;}=1; // 1 = attackable; 2 (Rest) is a shield in the client (LC_OTHER_ALTAR_SHIELD_TIPS)
    public double ProtectFactor {get;init;}=1.0;
    public long HonorPerLevel {get;init;}=1000;
    public bool StrongholdBuffs {get;init;}=true;
    // Explicit test option (only scripts/new-endgame-rules.py --variant kvk): city placed next to this point on KvK entry.
    public (double X,double Y,double MaxDistance)? TestEntryNear {get;init;}
    // Explicit test balance (only --variant kvk): every stronghold (holy sites too) gets this garrison instead of the tables.
    public (int BarbarianId,int Count)? TestStrongholdGarrison {get;init;}
}

public sealed record LocalEndgameSettings(string Revision,LocalRealmServer[] Servers,LocalMigrationSettings Migration,LocalCrystalSettings Crystal,LocalKvkSettings Kvk)
{
    public LocalAmberSettings Amber {get;init;}=new(false);
    // local-crystal-v1: after the season ends, unused crystal and the crystal mine work are removed (CRYSTAL_TRANSFORM_DESC).
    public bool CrystalSeasonEndReset {get;init;}=true;
    public const string Prefix="local-endgame-";
    public static LocalEndgameSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalEndgameSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public LocalRealmServer? Server(int id)=>Servers.FirstOrDefault(s=>s.Id==id);
    public LocalRealmServer Home=>Servers[0];
    public LocalRealmServer? LostKingdom=>Servers.FirstOrDefault(s=>s.LostKingdom);

    public static LocalEndgameSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("endgame",out var e) || !e.GetProperty("enabled").GetBoolean())return null;
        var revision=e.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith(Prefix,StringComparison.Ordinal))throw new InvalidDataException("Endgame rule revision must start with "+Prefix);
        static T Get<T>(JsonElement s,string name,T fallback,Func<JsonElement,T> read)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var v)?read(v):fallback;
        static JsonElement Part(JsonElement s,string name)=>s.ValueKind==JsonValueKind.Object && s.TryGetProperty(name,out var x)?x:default;
        static int[] Ints(JsonElement v)=>v.EnumerateArray().Select(x=>x.GetInt32()).ToArray();
        static long[] Longs(JsonElement v)=>v.EnumerateArray().Select(x=>x.GetInt64()).ToArray();
        var servers=e.GetProperty("servers").EnumerateArray().Select(s=>new LocalRealmServer(s.GetProperty("id").GetInt32(),s.GetProperty("name").GetString()??"",
            Get(s,"mapType","Sever_Map_G1_1_v2",v=>v.GetString()??""),Get(s,"migrationTarget",false,v=>v.GetBoolean()),Get(s,"lostKingdom",false,v=>v.GetBoolean()))).ToArray();
        if(servers.Length==0 || servers[0].Id!=1 || servers[0].LostKingdom)throw new InvalidDataException("endgame.servers must start with the home kingdom 1");
        if(servers.Select(s=>s.Id).Distinct().Count()!=servers.Length || servers.Any(s=>s.Id is <1 or >99999 || s.Name.Length is 0 or >40 || s.MapType.Length==0))
            throw new InvalidDataException("endgame.servers: unique ids 1..99999 with name and mapType");
        if(servers.Count(s=>s.LostKingdom)>1)throw new InvalidDataException("endgame.servers: at most one Lost Kingdom instance");
        var m=Part(e,"migration");
        var migration=new LocalMigrationSettings(Get(m,"enabled",false,v=>v.GetBoolean()),Get(m,"minCityHall",16,v=>v.GetInt32()),Get(m,"maxPower",0L,v=>v.GetInt64()),
            Get(m,"usePassports",true,v=>v.GetBoolean()),Get(m,"passCosts",Array.Empty<int>(),Ints),Get(m,"passPowerSteps",Array.Empty<long>(),Longs),
            Get(m,"cooldownSeconds",0,v=>v.GetInt32()),Get(m,"requireNoAlliance",true,v=>v.GetBoolean()),Get(m,"requireTroopsHome",true,v=>v.GetBoolean()),
            Get(m,"testPassGrant",0,v=>v.GetInt32()))
        {RemoveUnprotectedResources=Get(m,"removeUnprotectedResources",true,v=>v.GetBoolean()),RandomPosition=Get(m,"randomPosition",true,v=>v.GetBoolean()),ClientSwitches=Get(m,"clientSwitches",new[]{"relocate_version_time","relocate_v2_version_time"},v=>v.EnumerateArray().Select(x=>x.GetString()??"").ToArray())};
        if(migration.MinCityHall is <1 or >25 || migration.MaxPower<0 || migration.CooldownSeconds<0 || migration.PassCosts.Any(c=>c<0) || migration.TestPassGrant is <0 or >1000 ||
           migration.PassPowerSteps.Length!=0 && migration.PassPowerSteps.Length+1!=migration.PassCosts.Length)
            throw new InvalidDataException("endgame.migration values out of range");
        var c=Part(e,"crystalTech");
        var crystal=new LocalCrystalSettings(Get(c,"enabled",false,v=>v.GetBoolean()),Get(c,"unlock","kvk",v=>v.GetString()??""),
            Get(c,"minCityHall",25,v=>v.GetInt32()),Get(c,"testCrystalGrant",0L,v=>v.GetInt64()))
            {TestDurationFactor=Get(c,"testDurationFactor",1.0,v=>v.GetDouble()),Seckill=Get(c,"seckill",true,v=>v.GetBoolean())};
        if(crystal.Unlock!="kvk" || crystal.MinCityHall is <1 or >25 || crystal.TestCrystalGrant is <0 or >100_000_000 ||
           !double.IsFinite(crystal.TestDurationFactor) || crystal.TestDurationFactor is <=0 or >1)
            throw new InvalidDataException("endgame.crystalTech: unlock kvk, minCityHall 1..25, testCrystalGrant 0..1e8, testDurationFactor (0..1]");
        var k=Part(e,"kvk");
        var kvk=new LocalKvkSettings(Get(k,"enabled",false,v=>v.GetBoolean()),Get(k,"lostKingdomId",0,v=>v.GetInt32()),Get(k,"schedule","anchor",v=>v.GetString()??""),
            Get(k,"anchorUnixSeconds",0L,v=>v.GetInt64()),Get(k,"prepareHours",24,v=>v.GetInt32()),Get(k,"openHours",168,v=>v.GetInt32()),
            Get(k,"repeatHours",0,v=>v.GetInt32()),Get(k,"minCityHall",1,v=>v.GetInt32()),Get(k,"returnAtEnd",true,v=>v.GetBoolean()),
            Get(k,"participants",new[]{1},Ints))
        {
            Season=Get(k,"season",1,v=>v.GetInt32()),Mode=Get(k,"mode",2,v=>v.GetInt32()),Schema=Get(k,"schema",401,v=>v.GetInt32()),
            MapName=Get(k,"mapName","LostLand_Map_1_2_v2",v=>v.GetString()??""),PassesOpen=Get(k,"passesOpen",true,v=>v.GetBoolean()),
            PreviewEvent=Get(k,"previewEvent",true,v=>v.GetBoolean()),LandPointsFile=Get(k,"landPointsFile",(string?)null,v=>v.GetString()),
            Combat=Get(Part(k,"combat"),"enabled",true,v=>v.GetBoolean()),PassGarrisonBarbarian=Get(Part(k,"combat"),"passGarrisonBarbarian",52,v=>v.GetInt32()),
            PassGarrisonCount=Get(Part(k,"combat"),"passGarrisonCount",3,v=>v.GetInt32()),OpenStatus=Get(Part(k,"combat"),"openStatus",1,v=>v.GetInt32()),
            ProtectFactor=Get(Part(k,"combat"),"protectFactor",1.0,v=>v.GetDouble()),HonorPerLevel=Get(Part(k,"combat"),"honorPerLevel",1000L,v=>v.GetInt64()),
            StrongholdBuffs=Get(Part(k,"combat"),"strongholdBuffs",true,v=>v.GetBoolean()),
            TestStrongholdGarrison=Get<(int,int)?>(Part(k,"combat"),"testStrongholdGarrison",null,v=>(v.GetProperty("barbarianId").GetInt32(),v.GetProperty("count").GetInt32())),
            TestEntryNear=Get<(double,double,double)?>(k,"testEntryNear",null,v=>(v.GetProperty("x").GetDouble(),v.GetProperty("y").GetDouble(),
                v.TryGetProperty("maxDistance",out var md)?md.GetDouble():180)),
            Strongholds=Get(k,"strongholds",Array.Empty<LocalKvkStronghold>(),v=>v.EnumerateArray().Select(s=>new LocalKvkStronghold(
                s.GetProperty("type").GetInt32(),s.GetProperty("x").GetDouble(),s.GetProperty("y").GetDouble())).ToArray())
        };
        if(kvk.Enabled && (kvk.LostKingdomId is <=10000 or >=20000 || kvk.Mode<=0 || kvk.MapName.Length==0 ||
           kvk.Strongholds.Any(s=>s.X is <60 or >7140 || s.Y is <60 or >7140)))
            throw new InvalidDataException("endgame.kvk: lostKingdomId 10001..19999 (Utils.IsLostLandServer), mode, mapName, strongholds inside the map");
        if(kvk.OpenStatus is not (1 or 2) || kvk.ProtectFactor is <0 or >100 || kvk.HonorPerLevel is <0 or >1_000_000_000 || kvk.PassGarrisonCount is <0 or >1000)
            throw new InvalidDataException("endgame.kvk.combat: openStatus 1|2, protectFactor 0..100, honorPerLevel 0..1e9, passGarrisonCount 0..1000");
        if(kvk.Enabled && (servers.All(s=>s.Id!=kvk.LostKingdomId || !s.LostKingdom) || kvk.Schedule is not ("anchor" or "always") ||
           kvk.PrepareHours<0 || kvk.OpenHours<1 || kvk.RepeatHours<0 || kvk.RepeatHours!=0 && kvk.RepeatHours<kvk.PrepareHours+kvk.OpenHours ||
           kvk.Participants.Length==0 || kvk.Participants.Any(p=>servers.All(s=>s.Id!=p || s.LostKingdom))))
            throw new InvalidDataException("endgame.kvk: lostKingdomId must name the lostKingdom server; participants must be home kingdoms");
        // Client gate (LostLandHandler.IsKvkConquerModeOpen): crystal buildings/research exist only while the player's
        // Lost Kingdom entry runs in mode LL4 (16), LL14 (16384) or LL20 (1048576).
        if(crystal.Enabled && (!kvk.Enabled || kvk.Mode is not (16 or 16384 or 1048576)))
            throw new InvalidDataException("endgame.crystalTech needs endgame.kvk with mode 16 (LL4), 16384 or 1048576");
        var a=Part(e,"amber");
        var amber=new LocalAmberSettings(Get(a,"enabled",false,v=>v.GetBoolean()),Get(a,"testAmberGrant",0L,v=>v.GetInt64()),Get(Part(a,"trials"),"enabled",false,v=>v.GetBoolean()));
        if(amber.TestAmberGrant is <0 or >100_000_000)throw new InvalidDataException("endgame.amber.testAmberGrant 0..1e8");
        if(amber.Enabled && !kvk.Enabled)throw new InvalidDataException("endgame.amber needs endgame.kvk");
        // Heliamber is the season 1 resource (AMBER_RESOURCE), crystal the conquest-season resource; the client shows either in HUD
        // slot 6 (UIObjectMapHudPanel.SetRssUIShow), so one season runs one of them.
        if(amber.Enabled && crystal.Enabled)throw new InvalidDataException("endgame.amber and endgame.crystalTech exclude each other (one season resource)");
        return new(revision,servers,migration,crystal,kvk){Amber=amber,CrystalSeasonEndReset=Get(c,"seasonEndReset",true,v=>v.GetBoolean())};
    }
}
