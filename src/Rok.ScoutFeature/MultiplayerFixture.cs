using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.PowerV131;
using Rok.TrainingV105;

// Explicit test fixture "multiplayer" (docs/local-rules/multiplayer-fixture.md), never a game
// result: raises ONE character of a disposable New-TestDatabase clone to a target City Hall
// through the regular stores of the composed server (same rules, power observers, build queue,
// terms and outboxes as the API path). A manual clock in the past replays every original
// upgrade/construction/training duration back to back ("time lapse"), so no job is running
// afterwards and all completion times lie before the real start. Missing resources are topped
// up before each step and reset to the original balances at the end (test balances, logged).
// Enabled only by ROK_MULTIPLAYER_FIXTURE=<clone.json>; writes only that clone.
// Optional: ROK_MULTIPLAYER_FIXTURE_RESEARCH completes techniques (with their original prerequisite
// closure) through ResearchTaskStore/DurableTaskStore; ROK_MULTIPLAYER_FIXTURE_COMMANDER grants
// marked commander test items (and "awaken-ready" prepares one hero) through LocalCommanderStore.
public static class MultiplayerFixture
{
    private sealed class ManualClock(DateTimeOffset start):TimeProvider
    {
        public DateTimeOffset Now=start;
        public override DateTimeOffset GetUtcNow()=>Now;
    }
    private static readonly string[] Kinds=["food","wood","stone","gold"];
    private static readonly (string Kind,string Column)[] Costs=[("food","Food"),("wood","Wood"),("stone","Stone"),("gold","Coin")];
    // Preset hall25 test items: Book 110 x1 (City Hall 25), item 109 x2 (Castle 17 -> 2), item 145 x2 (Watchtower 8 -> 2).
    // Castle 17 -> 3 (5x 109) stays short on purpose: normal upgrade refused (121), instant pays the shortfall in gems.
    internal static readonly IReadOnlyDictionary<int,long> Hall25Items=new Dictionary<int,long>{[109]=2,[110]=1,[145]=2};
    private const long Hall25Margin=5_000_000;
    // -FixtureItems all: a few of every usable items_items category (docs/local-rules/items.md, "Testguthaben").
    internal static readonly IReadOnlyDictionary<int,long> ItemFixtureAll=new SortedDictionary<int,long>
    {
        // Resource packs (OpType 1/2): food, wood, stone, gold 10k/50k
        [1]=10,[2]=5,[7]=10,[8]=5,[13]=10,[14]=5,[19]=10,[20]=5,
        // Speedups (OpType 3): universal 1 min/15 min/60 min/3 h, building, training, research, healing
        [34]=20,[35]=20,[36]=10,[37]=5,[62]=10,[72]=10,[82]=10,[92]=10,
        // Commander XP books (OpType 16)
        [128]=50,[129]=20,[130]=20,[147]=5,
        // Teleports (OpType 6): random, targeted, beginner
        [44]=3,[45]=3,[111]=2,
        // Peace shields (OpType 8): 8 h, 24 h
        [49]=3,[50]=2,
        // Action point recovery (OpType 17)
        [124]=5,[125]=3,[182]=10,
        // Fog item (OpType 26, local-world-discovery-v1 ApiOpenFogMapReq)
        [181]=3,
        // Tavern keys (OpType 7): silver, gold
        [47]=10,[48]=5,
        // Sculptures: universal (OpType 21) and Scipio (hero 14)
        [10002]=20,[10003]=20,[10140]=50,
        // Rename (OpType 10)
        [133]=2,
        // VIP points (OpType 23 and the _OPEN variant OpType 27)
        [151]=10,[152]=10,[154]=2,[191]=2,
        // Fixed-content chest (OpType 33), random chests (OpType 2 Target 2, 37), choice chests (OpType 2 Target 3)
        [5002]=5,[7003]=5,[7004]=5,[7029]=3,[8001]=3,[8005]=3,[8006]=3,
        // Armour/equipment chests (OpType 2 SubType 6): random blueprint fragments/materials, choice of chest-armour fragments
        [7049]=3,[7050]=3,[7051]=3,[8018]=3,
        // City decoration (city skin, OpType 28): skin 301 for 3 days (local-city-skins-v1, docs/local-rules/items.md)
        [302]=1,
    };
    // -FixtureItems shop2 (feature/shop-items-2, docs/local-rules/items.md "local-item-use-v2", vip-shop.md): sellable items,
    // group chests, training capacity, fog and elite summon items, plus VIP points up to SVIP (1 810 x 5 000 = 9 050 000:
    // VIP 20, black market and VIP wheel with 25 paid spins of NormalPoint).
    internal static readonly IReadOnlyDictionary<int,long> ItemFixtureShop2=new SortedDictionary<int,long>
    {
        [166]=5,[4041]=10,[2901]=3,[184]=2,[185]=1,[181]=5,[161]=2,[162]=1,[160]=1810,
    };
    // -FixtureItems buffs (local-item-buffs-v1 / local-city-skins-v1, docs/local-rules/items.md): buff items of every
    // OpType 4 kind and two castle skin items for the client test of the city-buff page, the HUD and the city look.
    internal static readonly IReadOnlyDictionary<int,long> ItemFixtureBuffs=new SortedDictionary<int,long>
    {
        // Resource production 1001-1004 (+25 %, 8 h): food, wood, stone, gold
        [102]=1,[104]=1,[106]=1,[108]=1,
        // Gathering 2000 (+50 %, 24 h / 8 h; durations add up)
        [112]=2,[122]=2,
        // Attack 3000 (+5 % 12 h, +10 % 24 h), defence 4000 (+5 % 12 h), anti-scout 13003 (24 h): replace each other
        [113]=2,[134]=1,[115]=2,[117]=1,
        // March size 12005 (+25 % / +50 %, 4 h)
        [120]=2,[121]=1,
        // City skins: 327 = skin 313 Heliopolis (permanent, attack +3 %, training speed +3 %), 302 = skin 301 (3 days)
        [327]=1,[302]=1,
        // local-city-skins-v2, one item per further skin category (all permanent unless noted):
        // 3002 nameplate 3002, 72003 city effect 72001 Neptune's Tapestry (generalcastleeffect), 71003 teleport effect 71001
        // Supreme Sword (60 days), 70006 march effect 70002 Supreme Diadem (60 days), 4440 title 7004 (OpType 35 AutoSkin,
        // 60 days), 77000 battle report 77000, 75000 chat bubble 75000. Effect skins with SVIP 1 (72000/71000/70000 ...)
        // are not listed by the client for players without SVIP (SkinHandler.GetSkinCfgByCat), so they are not used here.
        [3002]=1,[72003]=1,[71003]=1,[70006]=1,[4440]=1,[77000]=1,[75000]=1,
        // local-avatars-v1 (docs/local-rules/items.md, "Avatar und Avatarrahmen"): 2001 avatar frame 2001 (AutoSkin, permanent),
        // 237 avatar 1009 img_player_head_Ryu_1 (own frame, AutoSkin LastTime 0 = permanent)
        [2001]=1,[237]=1,
        // Teleport items (OpType 6) for the relocation with the teleport effect skin 71003 -> 71001: 44 targeted
        // teleport (Target 1) x2, 45 random teleport (Target 2) x2.
        [44]=2,[45]=2,
    };
    // Watchtower (building_Building type 8, GuardTower); test gems for instant item-cost rows inside the time lapse.
    internal const int GuardTowerType=8;
    internal const int ScoutCampType=28;
    internal const string GuardTowerId="local-guard-tower";
    private const long InstantGemTopUp=10_000_000_000;

    // Provisions the Watchtower at level 1 (fixed id, 0/0, like the City Wall of new-character-v1) in one
    // transaction with the observed-peak update; same insert as the login rule local-guard-tower-v1
    // (LocalGuardTower). Only for the explicit fixture; refuses an existing tower.
    internal static string ProvisionGuardTower(NpgsqlDataSource data,NativePowerStore power,long account,long character)
    {
        using var db=data.OpenConnection();using var tx=db.BeginTransaction();
        if(!LocalGuardTower.Insert(db,tx,account,character))throw new InvalidDataException("Watchtower already present or no City Hall");
        power.ObserveLocalTroops(db,tx,account,character); // generic observed-peak update (projection includes buildings)
        tx.Commit();
        return GuardTowerId;
    }

    // -FixtureUpgradeItems (docs/local-rules/multiplayer-fixture.md): per item-cost building the level the fixture
    // reaches and whose NEXT row costs the item - Castle 17 L1 (-> 2: item 109, Alliance Center 2), Watchtower 8 L1
    // (-> 2: item 145), Formation 46 L2 (-> 3: item 60019, City Hall 21). Original rows building_Building 1702/802/4603.
    internal static readonly (int Type,int Level)[] UpgradeItemTargets=[(17,1),(GuardTowerType,1),(46,2)];
    // -FixtureWarBooks (local-warbooks-v1, docs/local-rules/formation.md): marked war-book test items - formation coins
    // 60000/60001 (shop, recycling), refine stones 60031/60032, recast 60033, random war-book chest 62011 (Target 7),
    // formation choice chests 62043/62044 (Target 6, as sold by formation_warbook_normal_shop) - and seven war books:
    // Bogenformation (formation 1) quality 4 for all four slots (one with an inscription), quality 5 slot 1, quality 3 slots 1/2.
    // local-warbook-upgrades-v1 (upgrade page tabs): inscription items fitting the Bogenformation books (61000 special 1101,
    // 61176 rare 1102, 61028 ordinary 101 for the legendary book 75101001; 61112/61113 for the epic books 74101001/74201000),
    // sharpening stones 60036 (Smelt_Item_Id), conversion stones 64050 (Trans_Fms_Item_Id) and fragments 64052 (shown only),
    // and a second legendary book 75201002 (instrument, two inscriptions) for the two-inscription conversion cost.
    internal static readonly IReadOnlyDictionary<int,long> WarBookFixtureItems=new SortedDictionary<int,long>
        {[60000]=20,[60001]=300,[60031]=10,[60032]=10,[60033]=2,[62011]=2,[62043]=2,[62044]=1,
         [60036]=20,[64050]=20,[64052]=10,[61000]=2,[61176]=1,[61028]=1,[61112]=1,[61113]=1};
    internal static readonly IReadOnlyDictionary<int,long> WarBookRestFixtureItems=new SortedDictionary<int,long>{[64000]=1,[64001]=1,[8329]=2,[4274]=10};
    // warBookRest: free legendary Bogenformation books (slot 1 for converter 64001, slot 2 as a second 64000 target), each with a
    // formation-bound affix so the converter list (GetExclusiveWarBooks) shows them.
    internal static readonly int[] WarBookRestFixtureBooks=[75101001,75201002];
    internal static readonly int[] WarBookFixtureBooks=[74101001,74201000,74301000,74401000,75101001,73101000,73201000,75201002];
    private const long UpgradeItemMargin=1_000_000;
    // -FixtureCombatBonus (local-formation-combat-v1 A/B client test, docs/local-rules/formation.md "Boni im Kampf"):
    // commander -FixtureCommanderHero (14) gets the Bogenformation (formation_formation 1: 10006 normal damage +5 %) and,
    // per slot 1..4, the highest-quality fixture war book of that slot (75101001, 75201002, 74301000, 74401000) through the
    // regular war-book command (ApiOnWarBooksReq path, LocalWarBookStore.SetFormation activate=true).
    internal const int CombatBonusFormation=1;
    // -FixtureDispatch (local-formation-dispatch-v1, docs/local-rules/formation.md "Entsenden"): Formation building level 10
    // (buildingfunction_formation UnlockFunction 2) and five epic commanders for the dispatch conditions: 14 (exists) plus
    // 3, 15, 17, 18 composed from their own sculptures; each prepared like -FixtureCommander awaken-ready (star 4, level 40),
    // 14 awakened. Talent trees 1/3/4/5/6/7/8/9/11/12/14 (talent_hero). Action point items for the dispatch AP costs.
    internal const int DispatchFormationLevel=10;
    internal static readonly int[] DispatchFixtureHeroes=[14,3,15,17,18];
    internal const int EquipmentFixtureTalentWeapon=20134,EquipmentFixtureTalentTree=2;
    // -FixtureHeroSkin (local-city-skins-v3 hero skins, 8716): commander 148 composed from its sculptures and its hero skin
    // 100201 (skin_HeroSkin, present in the client hotfix CHF_skin_HeroSkin) unlocked; never a reward.
    internal const int HeroSkinFixtureHero=148,HeroSkinFixtureItem=100201;
    internal const int DispatchAwakenedHero=14;
    internal static readonly IReadOnlyDictionary<int,long> DispatchFixtureItems=new SortedDictionary<int,long>{[124]=5,[125]=2};

    // -FixturePvp plunder: peace shield items (items_items OpType 8) of the attacker B; 49 = 8 h (LastTime 28 800 s), two so a retry stays possible.
    internal static readonly IReadOnlyDictionary<int,long> PvpShieldItems=new SortedDictionary<int,long>{[49]=2};
    // -FixtureScout anti (feature/production-scouting): A gets the anti-scout spyglass 117 (13003, 24 h) x2 and the food
    // production buffs 102 (+25 %, 8 h) x2 / 101 (+25 %, 24 h) x1; B scouts A. Gold floor for the scout cost (100 x City Hall).
    internal static readonly IReadOnlyDictionary<int,long> ScoutFixtureItems=new SortedDictionary<int,long>{[101]=1,[102]=2,[117]=2};
    internal const long ScoutFixtureGold=20_000;

    // -FixturePvp plunder / -FixtureScout anti: castle A (fixture character) at its existing position or the placement centre
    // (the verified single-player spawn), castle B (opponent) wanted exactly one minimum castle distance north of it (same 48
    // grid as the ring search). Both go through WorldCastlePlacement (margin, distance and local-world-terrain-v2 checks):
    // a wanted spot on blocked terrain (chf-scout-001: 3465,5313 lies in a mountain) moves to the nearest free spot, at most
    // FixtureCastleDistanceFactor minimum distances from A. Castles already on blocked terrain are repaired first.
    internal const double FixtureCastleDistanceFactor=4;
    internal static object PlacePvpCastles(NpgsqlDataSource data,Rok.Persistence.WorldPlacementRules rules,long character,long opponent)
    {
        using var db=data.OpenConnection();using var tx=db.BeginTransaction();
        Rok.Persistence.WorldObjectRegistry.InitializeSchema(db,tx);
        var repaired=Rok.Persistence.WorldCastlePlacement.RepairBlockedCastles(db,tx,rules);
        var a=Rok.Persistence.WorldCastlePlacement.EnsureCastle(db,tx,character,rules,"{}",(rules.CenterX,rules.CenterY));
        var want=(X:a.X,Y:a.Y+rules.MinCastleDistance);
        var existing=Rok.Persistence.WorldObjectRegistry.Get(db,tx,Rok.Persistence.WorldCharIds.Castle(opponent));
        var b=existing??Rok.Persistence.WorldCastlePlacement.EnsureCastle(db,tx,opponent,rules,"{}",want);
        var distance=Rok.Persistence.WorldCastlePlacement.Distance(a.X,a.Y,b.X,b.Y);
        var maxDistance=rules.MinCastleDistance*FixtureCastleDistanceFactor;
        if(distance>maxDistance+0.001)
            throw new InvalidDataException($"PvP fixture castles {distance:0.##} apart (want <= {maxDistance}); opponent castle {(existing is null?"no free spot near the wanted position":"already placed")}");
        foreach(var c in new[]{a,b})
            if(!rules.TerrainClear(c.X,c.Y))throw new InvalidDataException($"Fixture castle {c.CharId} on blocked terrain at {c.X},{c.Y}");
        tx.Commit();
        var wantedFree=Rok.Persistence.WorldCastlePlacement.Distance(b.X,b.Y,want.X,want.Y)<0.001;
        return new{attacker=new{character=opponent,charId=b.CharId,x=b.X,y=b.Y,preplaced=existing is not null,wanted=new{x=want.X,y=want.Y},
                movedFromWanted=existing is null && !wantedFree,clientX=Math.Round(b.X/6,MidpointRounding.AwayFromZero),clientY=Math.Round(b.Y/6,MidpointRounding.AwayFromZero)},
            defender=new{character,charId=a.CharId,x=a.X,y=a.Y,clientX=Math.Round(a.X/6,MidpointRounding.AwayFromZero),clientY=Math.Round(a.Y/6,MidpointRounding.AwayFromZero)},
            distance,minCastleDistance=rules.MinCastleDistance,maxDistance,
            terrain=rules.Terrain is { } t?new{revision=Rok.Persistence.WorldTerrainMask.Revision,mapTypes=t.MapTypes,clearance=rules.TerrainClearance,blockedCells=t.BlockedCells}:null,
            terrainRepairs=repaired.Select(r=>new{charId=r.CharId,fromX=r.FromX,fromY=r.FromY,toX=r.ToX,toY=r.ToY}),
            rule="local-world-placement-v1 + local-world-terrain-v2 (EnsureCastle: nearest free spot to the preferred position)"};
    }

    private static int Env(string name,int fallback)=>Environment.GetEnvironmentVariable(name) is { Length:>0 } v?int.Parse(v,CultureInfo.InvariantCulture):fallback;

    public static void Run(string receipt,string output,string connection,ConstructionRules construction,CityUpgradeRules cityRules,
        NativePowerStore power,NativeBuildingSpeedups? speedups,Func<TimeProvider,TrainingStore> training,LocalEquipmentStore? equipment=null,
        Rok.Persistence.NativeBasisRules? techniqueRules=null,LocalTroopRules? troops=null,LocalCommanderStore? commanders=null,
        Func<string,Dictionary<string,JsonElement>[]>? tables=null,Rok.Persistence.WorldPlacementRules? placement=null,LocalAllianceStore? alliances=null)
    {
        TrainingComponentChecks.ValidateRecoveryTarget(receipt,"native-feature");
        if(File.Exists(output))throw new IOException("Preserve existing fixture evidence: "+output);
        var character=(long)Env("ROK_MULTIPLAYER_FIXTURE_CHARACTER",1);
        var reference=(long)Env("ROK_MULTIPLAYER_FIXTURE_LAYOUT_CHARACTER",2); // read only: preferred positions
        var hallTarget=Env("ROK_MULTIPLAYER_FIXTURE_HALL",10);
        var infantry=Env("ROK_MULTIPLAYER_FIXTURE_INFANTRY",2000);
        var gems=Env("ROK_MULTIPLAYER_FIXTURE_GEMS",10000);
        // Optional explicit test balance floor for food/wood/stone/gold after the fixture (0 = original balances).
        var resourceFloor=Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_RESOURCES") is { Length:>0 } floorText?long.Parse(floorText,CultureInfo.InvariantCulture):0L;
        if(resourceFloor is <0 or >10_000_000_000)throw new ArgumentException("-FixtureResources must be 0..10000000000");
        // Preset "equipment" (docs/local-rules/multiplayer-fixture.md): additionally the Smithy (type 31,
        // City Hall 16) and the explicit equipment test allocation of local-equipment-v1.
        var preset=Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_PRESET") is { Length:>0 } named?named:"multiplayer";
        if(preset is not ("multiplayer" or "equipment" or "hall25"))throw new ArgumentException("Unknown fixture preset: "+preset);
        if(preset=="equipment" && equipment is null)throw new InvalidDataException("Preset equipment requires local-equipment-v1 (ROK_LOCAL_GAME_RULES with commanders and equipment)");
        var smithyType=equipment?.Rules.Settings.SmithyBuildingType??31;
        var extraTypes=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_EXTRA_TYPES")??(preset=="equipment"?"17,"+smithyType:"17"))
            .Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).Select(t=>int.Parse(t,CultureInfo.InvariantCulture)).ToArray();
        var commanderMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_COMMANDER")??"").Trim();
        var commanderHero=Env("ROK_MULTIPLAYER_FIXTURE_COMMANDER_HERO",14);
        // Optional explicit item test allocation ("all": a few of every usable item category, ItemFixtureAll).
        var itemMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_ITEMS")??"").Trim();
        if(itemMode is not ("" or "all" or "buffs" or "shop2"))throw new ArgumentException("-FixtureItems must be empty, all, buffs or shop2");
        // Optional closed-fog setup ("closed", New-TestDatabase -FixtureFog closed): scout camp (type 28) through the
        // regular stores and no stored fog raster, so local-scout-v1 creates a new closed raster at the next ApiFogReq.
        var fogMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_FOG")??"").Trim();
        if(fogMode is not ("" or "closed"))throw new ArgumentException("-FixtureFog must be empty or closed");
        // Optional guide state ("alliance", New-TestDatabase -FixtureGuides alliance): the alliance guide trigger
        // tutorials count as finished for every character of the clone (client UI state, local-client-values-v1).
        var guideMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_GUIDES")??"").Trim();
        if(guideMode is not ("" or "alliance"))throw new ArgumentException("-FixtureGuides must be empty or alliance");
        if(guideMode.Length>0 && LocalClientRules.Values is null)
            throw new InvalidDataException("-FixtureGuides requires clientValues (local-client-values-v1) enabled in ROK_LOCAL_GAME_RULES");
        // Optional -FixtureAlliance <abbr>: A founds an open alliance, B (layout reference character) joins (regular store).
        var allianceAbbr=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_ALLIANCE")??"").Trim();
        if(allianceAbbr.Length>0 && LocalAllianceRules.AbbrError(allianceAbbr)!=LocalAllianceCodes.Ok)throw new ArgumentException("-FixtureAlliance must be a valid alliance abbreviation (2-4 letters/digits)");
        if(allianceAbbr.Length>0 && alliances is null)throw new InvalidDataException("-FixtureAlliance requires alliance.enabled (local-alliance-v1) in ROK_LOCAL_GAME_RULES");
        if(itemMode.Length>0 && commanders is null)throw new InvalidDataException("Item fixture requires local-commanders-v1 (test item allocation)");
        // Optional -FixtureUpgradeItems: Castle/Watchtower/Formation at a level whose next row costs an item, their next-row
        // prerequisites, exactly those items and test resources (UpgradeItemTargets); needs the item-cost rows and commanders.
        var upgradeItemsText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_UPGRADE_ITEMS")??"").Trim();
        if(upgradeItemsText is not ("" or "0" or "1"))throw new ArgumentException("-FixtureUpgradeItems must be a switch (0/1)");
        var upgradeItems=upgradeItemsText=="1";
        // Optional -FixtureWarBooks: war-book test items and war books (needs the Formation building of -FixtureUpgradeItems).
        var warBooksText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_WAR_BOOKS")??"").Trim();
        if(warBooksText is not ("" or "0" or "1"))throw new ArgumentException("-FixtureWarBooks must be a switch (0/1)");
        var warBooks=warBooksText=="1";
        if(warBooks && (!upgradeItems || commanders is null || LocalWarBookStore.Current is null))
            throw new InvalidDataException("-FixtureWarBooks requires -FixtureUpgradeItems (Formation building), local-commanders-v1 and formation.warBooks");
        // Optional -FixtureDispatch: Formation 10 and prepared commanders (needs -FixtureUpgradeItems and formation.dispatch).
        var dispatchText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_DISPATCH")??"").Trim();
        if(dispatchText is not ("" or "0" or "1"))throw new ArgumentException("-FixtureDispatch must be a switch (0/1)");
        var dispatch=dispatchText=="1";
        if(dispatch && (!upgradeItems || commanders is null || LocalFormationDispatchStore.Current is null))
            throw new InvalidDataException("-FixtureDispatch requires -FixtureUpgradeItems (item-cost rows), local-commanders-v1 and formation.dispatch");
        // Optional -FixtureHeroSkin: commander 148 and its hero skin 100201 (needs local-commanders-v1 and citySkins with avatars).
        var heroSkinText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_HERO_SKIN")??"").Trim();
        if(heroSkinText is not ("" or "0" or "1"))throw new ArgumentException("-FixtureHeroSkin must be a switch (0/1)");
        var heroSkin=heroSkinText=="1";
        // The fixture runs before the server composes the skin store: the same store is built here from the rules.
        var skinStore=!heroSkin?null:LocalCitySkinStore.Current??(LocalCitySkinSettings.Current is { } skinSettings && tables is not null && LocalAvatarSettings.Current is not null
            ?new LocalCitySkinStore(connection,skinSettings,new LocalCitySkinRules(tables,true)):null);
        if(heroSkin && (commanders is null || skinStore is not {Rules.Avatars:true}))
            throw new InvalidDataException("-FixtureHeroSkin requires local-commanders-v1 and citySkins with avatars (hero skins)");
        // Optional -FixtureCombatBonus: Bogenformation and four worn war books on the fixture commander (needs -FixtureWarBooks).
        var combatBonusText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_COMBAT_BONUS")??"").Trim();
        if(combatBonusText is not ("" or "0" or "1"))throw new ArgumentException("-FixtureCombatBonus must be a switch (0/1)");
        var combatBonus=combatBonusText=="1";
        if(combatBonus && !warBooks)throw new InvalidDataException("-FixtureCombatBonus requires -FixtureWarBooks");
        if(upgradeItems && (commanders is null || LocalGameRules.Current is not {AdmitItemCostRows:true}))
            throw new InvalidDataException("-FixtureUpgradeItems requires buildings.admitItemCostRows and local-commanders-v1 (test item allocation)");
        if(character<1 || character==reference || hallTarget is <2 or >25 || infantry is <0 or >100000 || gems is <-1 or >1000000 ||
           commanderMode is not ("" or "items" or "awaken-ready" or "skills-max" or "tavern-v2") || commanderHero<1)
            throw new ArgumentException("Bounded multiplayer fixture parameters required");
        if(commanderMode.Length>0 && commanders is null)throw new InvalidDataException("Commander fixture requires local-commanders-v1");
        // Optional two-client PvP setup ("plunder", New-TestDatabase -FixturePvp plunder; docs/local-rules/multiplayer-fixture.md):
        // the layout reference character (B) gets T1 infantry and peace shield items, the fixture character (A) exactly
        // storage protection + ROK_MULTIPLAYER_FIXTURE_PVP_LOOT per resource, and both castles one minimum castle distance apart.
        var pvpMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_PVP")??"").Trim();
        var pvpInfantry=Env("ROK_MULTIPLAYER_FIXTURE_PVP_INFANTRY",1000);
        var pvpLoot=Env("ROK_MULTIPLAYER_FIXTURE_PVP_LOOT",1000);
        if(pvpMode is not ("" or "plunder"))throw new ArgumentException("-FixturePvp must be empty or plunder");
        // core-100 -FixturePvpDefenderShield (with -FixturePvp plunder): the defender A also gets peace shield items 49 x2, so the
        // shield lock (attack on a shielded city, shield raised while an attack marches) is testable with two clients.
        var pvpDefenderShieldText=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_PVP_DEFENDER_SHIELD")??"").Trim();
        if(pvpDefenderShieldText is not ("" or "0" or "1"))throw new ArgumentException("-FixturePvpDefenderShield must be a switch (0/1)");
        var pvpDefenderShield=pvpDefenderShieldText=="1";
        if(pvpDefenderShield && pvpMode!="plunder")throw new ArgumentException("-FixturePvpDefenderShield requires -FixturePvp plunder");
        var scoutMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_SCOUT")??"").Trim();
        if(scoutMode is not ("" or "anti"))throw new ArgumentException("-FixtureScout must be empty or anti");
        if(scoutMode.Length>0 && (preset!="multiplayer" || pvpMode.Length>0 || commanders is null || placement is null))
            throw new InvalidDataException("-FixtureScout requires -Preset multiplayer, local-commanders-v1 and worldMap.placement, and excludes -FixturePvp");
        if(pvpMode.Length>0)
        {
            if(preset!="multiplayer")throw new ArgumentException("-FixturePvp requires -Preset multiplayer");
            if(commanders is null)throw new InvalidDataException("-FixturePvp requires local-commanders-v1 (peace shield test allocation)");
            if(tables is null || placement is null)throw new InvalidDataException("-FixturePvp requires the original tables and worldMap.placement (ROK_LOCAL_GAME_RULES)");
            if(pvpInfantry is <1 or >100000 || pvpLoot is <1 or >1_000_000)throw new ArgumentException("-FixturePvpInfantry 1..100000 and -FixturePvpLoot 1..1000000 required");
            if(resourceFloor>0)throw new ArgumentException("-FixtureResources conflicts with -FixturePvp (the defender gets exactly storage protection + loot)");
        }
        // Preset "hall25" (local-building-items-v1 client test): City Hall 24 with every original prerequisite of
        // City Hall 25 and the marked test items of Hall25Items (granted through the commander test allocation).
        if(preset=="hall25" && (hallTarget!=24 || commanders is null))
            throw new ArgumentException("Preset hall25 requires -FixtureHall 24 and local-commanders-v1 (test item allocation)");
        // Star 4 needs commander level 40 (hero_Star), the City Hall cap reaches it only from Hall 11 on.
        if(commanderMode is "awaken-ready" or "skills-max" && commanders!.Rules.LevelCap(4,hallTarget)<commanders.Rules.LevelCap(4,25))
            throw new ArgumentException("Commander fixture awaken-ready requires -FixtureHall 11 or higher (commander level cap)");

        using var data=NpgsqlDataSource.Create(connection);
        object? Sql(string sql,params object[] values)
        {using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);return c.ExecuteScalar();}
        void Exec(string sql,params object[] values)
        {using var db=data.OpenConnection();using var c=new NpgsqlCommand(sql,db);foreach(var v in values)c.Parameters.AddWithValue(v);c.ExecuteNonQuery();}
        var account=Sql("SELECT account_id FROM characters WHERE id=$1",character) as long? ?? throw new InvalidDataException("Fixture character absent");
        long BalanceOf(long who,string kind)=>Sql("SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",who,kind) as long?
            ??throw new InvalidDataException("Existing owned resource row required: "+kind);
        long Balance(string kind)=>BalanceOf(character,kind);
        var original=Kinds.Append("gems").ToDictionary(k=>k,Balance);
        var localTroopJobs=Sql("SELECT to_regclass('public.local_troop_training_jobs') IS NOT NULL") is true;
        long Running()=>RunningOf(character);
        long RunningOf(long who)=>(long)Sql("""
            SELECT (SELECT count(*) FROM buildings WHERE character_id=$1 AND coalesce(state,1) IN (2,3))
             +(SELECT count(*) FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building')
             +(SELECT count(*) FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND state='upgrading')
             +(SELECT count(*) FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND state='upgrading')
             +(SELECT count(*) FROM native_resource_build_v319_jobs WHERE character_id=$1 AND state='building')
             +(SELECT count(*) FROM native_training_v87_jobs WHERE character_id=$1 AND state IN ('queued','ready'))
             +(SELECT count(*) FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL)
            """+(localTroopJobs?"+(SELECT count(*) FROM local_troop_training_jobs WHERE character_id=$1 AND state IN ('queued','ready'))":""),who)!;
        if(Running()!=0)throw new InvalidDataException("Fixture character must start without running jobs");
        long opponentAccount=0;
        if(pvpMode.Length>0)
        {
            opponentAccount=Sql("SELECT account_id FROM characters WHERE id=$1",reference) as long? ?? throw new InvalidDataException("-FixturePvp opponent (layout reference character) absent");
            if(RunningOf(reference)!=0)throw new InvalidDataException("-FixturePvp opponent must start without running jobs");
        }
        if(!cityRules.Original.Buildings.ContainsKey((1,hallTarget)))throw new InvalidDataException("Original City Hall row absent");

        // Current completed levels: one building per type (Hall, Wall and single-instance types).
        Dictionary<int,(string Id,int Level)> City(long who)
        {
            var map=new Dictionary<int,(string,int)>();using var db=data.OpenConnection();
            using var c=new NpgsqlCommand("SELECT id,kind,level FROM buildings WHERE character_id=$1 AND coalesce(state,1)=1 AND native_schema=0 ORDER BY level DESC,id",db);
            c.Parameters.AddWithValue(who);using var r=c.ExecuteReader();
            while(r.Read()){var type=r.GetString(1)=="city_hall"?1:int.Parse(r.GetString(1),CultureInfo.InvariantCulture);map.TryAdd(type,(r.GetString(0),r.GetInt32(2)));}
            return map;
        }
        var before=City(character);
        var powerBefore=power.Read(account,character);

        // Optional test research: "t2".."t5" (techniques that unlock that troop tier for the character's
        // civilization, from training_Training) or "<type>[:<level>]"; closed over technique_technique
        // PreType/PreLevel and all lower levels. Its Academy level joins the building plan below.
        var researchTargets=new List<(long Type,long Level)>();
        // Training buildings of every requested tier (all four types incl. siege) at the original
        // training_Training BuildingLevel, so each unlocked unit is trainable right after the fixture.
        var trainingBuildings=new SortedDictionary<int,int>();
        foreach(var token in (Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_RESEARCH")??"").Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
        {
            if(token.Length==2 && (token[0] is 't' or 'T') && token[1] is >='2' and <='5')
            {
                var civ=troops??throw new InvalidDataException("Tier research tokens require the local troop rules");
                if(Sql("SELECT civilization FROM characters WHERE id=$1",character) is int stored && stored is >=1 and <=15)civ=civ.For(stored);
                var tier=token[1]-'0';
                // "t5" means every military tier up to 5 (T2..T5 techniques of all four types, siege included).
                foreach(var unit in civ.Units.Values.Where(u=>u.Tier>=2 && u.Tier<=tier))
                {
                    if(unit.TechType>0)researchTargets.Add((unit.TechType,unit.TechLevel));
                    trainingBuildings[unit.BuildingType]=Math.Max(trainingBuildings.GetValueOrDefault(unit.BuildingType),Math.Max(1,unit.BuildingLevel));
                }
            }
            else
            {
                var parts=token.Split(':');
                if(parts.Length>2 || !long.TryParse(parts[0],NumberStyles.None,CultureInfo.InvariantCulture,out var type) ||
                   !long.TryParse(parts.Length==2?parts[1]:"1",NumberStyles.None,CultureInfo.InvariantCulture,out var level) || type<1 || level<1)
                    throw new ArgumentException("Research token must be t2..t5 or <type>[:<level>]: "+token);
                researchTargets.Add((type,level));
            }
        }
        var researchPlan=new List<Rok.Persistence.NativeTechniqueRuleRow>();long academyNeed=0;
        if(researchTargets.Count>0)
        {
            var techniques=techniqueRules?.Techniques??throw new InvalidDataException("Fixture research requires the technique rules (local-research-v1)");
            var known=new Dictionary<long,long>();
            using(var db=data.OpenConnection())
            using(var c=new NpgsqlCommand("SELECT type,level,state FROM technique_states WHERE character_id=$1 AND native_schema=$2",db))
            {
                c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(techniques.Schema);
                using var r=c.ExecuteReader();
                while(r.Read())
                {
                    if(Convert.ToInt64(r.GetValue(2),CultureInfo.InvariantCulture)!=1)throw new InvalidDataException("Fixture character must start without running research");
                    known[Convert.ToInt64(r.GetValue(0),CultureInfo.InvariantCulture)]=Convert.ToInt64(r.GetValue(1),CultureInfo.InvariantCulture);
                }
            }
            void Research(long type,long level)
            {
                for(var l=known.GetValueOrDefault(type)+1;l<=level;l++)
                {
                    var row=techniques.TryTypeLevel(techniques.Schema,type,l)??throw new InvalidDataException($"Original technique {type} L{l} absent");
                    foreach(var p in row.Prerequisites)Research(p.Type,p.Level);
                    academyNeed=Math.Max(academyNeed,row.RequiredAcademyLevel);
                    researchPlan.Add(row);known[type]=l;
                }
            }
            foreach(var (type,level) in researchTargets)Research(type,level);
        }

        // Original prerequisite closure (building_Building PreType/PreLevel, schema 0), depth first.
        var levels=before.ToDictionary(p=>p.Key,p=>p.Value.Level);
        var plan=new List<(int Type,int Level)>();
        void Ensure(int type,int level)
        {
            for(var l=levels.GetValueOrDefault(type)+1;l<=level;l++)
            {
                var row=cityRules.Row(type,l);
                for(var i=1;i<=3;i++)
                {
                    var pt=row["PreType"+i].GetInt32();var pl=row["PreLevel"+i].GetInt32();
                    if((pt==0)!=(pl==0))throw new InvalidDataException("Ambiguous original prerequisite");
                    if(pt!=0)Ensure(pt,pl);
                }
                plan.Add((type,l));levels[type]=l;
            }
        }
        Ensure(1,hallTarget);
        if(preset=="hall25")
        {
            // Original prerequisites of the next City Hall row (Hall 25: Wall 6 and Market 19 at 24).
            var next=cityRules.Row(1,hallTarget+1);
            for(var i=1;i<=3;i++){var pt=next["PreType"+i].GetInt32();if(pt>0)Ensure(pt,next["PreLevel"+i].GetInt32());}
        }
        foreach(var type in extraTypes)Ensure(type,1);
        // -FixtureDispatch: Formation 3..10 (item 60019 rows) through the instant item-cost path below; -FixtureUpgradeItems
        // then targets the next row 10 -> 11.
        if(dispatch)Ensure(46,DispatchFormationLevel);
        if(upgradeItems)
            foreach(var (type,level) in UpgradeItemTargets)
            {
                Ensure(type,level);
                // Original prerequisites of the next (item-cost) row, e.g. Alliance Center 2 for Castle 2.
                var next=cityRules.Row(type,levels[type]+1);
                if(CityUpgradeStore.RowItemCost(next) is null)throw new InvalidDataException($"Next row of type {type} L{levels[type]+1} has no item cost");
                for(var i=1;i<=3;i++){var pt=next["PreType"+i].GetInt32();if(pt>0)Ensure(pt,next["PreLevel"+i].GetInt32());}
            }
        if(fogMode=="closed")Ensure(ScoutCampType,1);
        foreach(var (type,level) in trainingBuildings)Ensure(type,level);
        if(academyNeed>0)Ensure((int)techniqueRules!.Techniques!.Execution.AcademyType,(int)academyNeed);
        if(levels.GetValueOrDefault(1)!=hallTarget)
            throw new InvalidDataException($"Requested research needs Academy {academyNeed}, which needs City Hall {levels.GetValueOrDefault(1)}: raise -FixtureHall");
        if(preset=="equipment" && !levels.ContainsKey(smithyType))throw new InvalidDataException("Preset equipment requires the Smithy in the plan");
        if(plan.Any(p=>p.Level==1 && p.Type is 1 or 2 or 3 or 6))throw new InvalidDataException("Fixture constructs only ordinary city buildings");
        var planned=plan.Sum(p=>cityRules.Row(p.Type,p.Level)["BuildingTime"].GetInt64()*1000)+(long)infantry*15_000+researchPlan.Sum(r=>r.DurationMilliseconds)
            +(pvpMode.Length>0?(long)pvpInfantry*15_000:0);
        // Last completion about one hour before the real start; nothing is due in the future.
        var clock=new ManualClock(DateTimeOffset.UtcNow.AddMilliseconds(-planned).AddHours(-1));
        var startedAt=clock.Now;

        using var constructions=new ConstructionStore(connection,construction,power.ObserveConstruction,clock);
        using var cities=new CityUpgradeStore(connection,cityRules,power.ObserveCityUpgrade,clock,speedups);
        if(!cities.OwnsHospitalUpgrades)throw new InvalidDataException("Fixture requires the local-game building admission (hospital upgrades in the city store)");
        var grants=new Dictionary<string,long>(StringComparer.Ordinal);
        void TopUp(IEnumerable<(string Kind,long Amount)> needs)
        {
            foreach(var (kind,amount) in needs)
            {
                var have=Balance(kind);if(have>=amount)continue;
                Exec("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,amount);
                grants[kind]=grants.GetValueOrDefault(kind)+amount-have;
            }
        }
        // Footprints exactly as ConstructionStore checks them; the reference city's position of the
        // same type is tried first (client-placed layout), then a scan from the centre outwards.
        IEnumerable<(int X,int Y)> Candidates(int type)
        {
            var preferred=new List<(int,int)>();
            using(var db=data.OpenConnection())
            using(var c=new NpgsqlCommand("SELECT coalesce(x,0),coalesce(y,0) FROM buildings WHERE character_id=$1 AND kind=$2 ORDER BY id",db))
            {
                c.Parameters.AddWithValue(reference);c.Parameters.AddWithValue(type.ToString(CultureInfo.InvariantCulture));
                using var r=c.ExecuteReader();while(r.Read())preferred.Add((r.GetInt32(0),r.GetInt32(1)));
            }
            foreach(var p in preferred)yield return p;
            for(var ring=0;ring<=30;ring++)
                for(var x=-ring;x<=ring;x++)for(var y=-ring;y<=ring;y++)
                    if(Math.Max(Math.Abs(x),Math.Abs(y))==ring)yield return(x,y);
        }
        bool Free(int type,int x,int y)
        {
            var hallNow=City(character)[1].Level;
            if(!construction.CitySizes.TryGetValue(hallNow,out var size))return false;
            var row=construction.Row(type,1);var w=row["Width"].GetInt32();var l=row["Length"].GetInt32();
            var min=-(size/2);var end=size/2+1;
            if(x<min || y<min || x+w>end || y+l>end)return false;
            using var db=data.OpenConnection();
            using var c=new NpgsqlCommand("SELECT kind,level,coalesce(x,0),coalesce(y,0) FROM buildings WHERE character_id=$1 AND coalesce(state,1)<>4",db);
            c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();
            while(r.Read())
            {
                var t=r.GetString(0)=="city_hall"?1:int.Parse(r.GetString(0),CultureInfo.InvariantCulture);
                var other=construction.Row(t,Math.Max(r.GetInt32(1),1));var ow=other["Width"].GetInt32();var ol=other["Length"].GetInt32();
                if(ow==0 || ol==0)continue;
                var anchor=t==1?NativeCityGeometry.TownCenterPosition():(r.GetInt32(2),r.GetInt32(3));
                if(x<anchor.Item1+ow && x+w>anchor.Item1 && y<anchor.Item2+ol && y+l>anchor.Item2)return false;
            }
            return true;
        }
        var steps=new List<object>();
        foreach(var (type,level) in plan)
        {
            var row=cityRules.Row(type,level);
            TopUp(Costs.Select(c=>(c.Kind,row[c.Column].GetInt64())));
            if(type==GuardTowerType && level==1)
            {
                // Watchtower (building_Building 801: footprint 0, 2 s, no prerequisite) has no original
                // construction path (ApplyLocalBuildings admits only footprints >= 1); provisioned like
                // the City Wall of new-character-v1 (fixed id, 0/0, level 1) with the peak kept current.
                steps.Add(new{store="guard-tower-provision",type,level,building=ProvisionGuardTower(data,power,account,character)});
            }
            else if(level>1 && CityUpgradeStore.RowItemCost(row) is { } itemCost)
            {
                // Item-cost rows (every level 25 row: Book 110; Watchtower 2-25: item 145; Castle: 109) inside the
                // time lapse: the inventory journal is time ordered (its last commit is real time), so the owned
                // stack must stay untouched. The original instant upgrade (local-seckill-v1, client
                // UIObjectUpgradeBuilding proto 15) pays the missing items with gems at shop_shop RealPrice;
                // these test gems are topped up here and reset at the end like every other test balance.
                if(Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,itemCost.ItemId) is not 0L)
                    throw new InvalidDataException($"Item-cost step {type}->{level} would consume owned item {itemCost.ItemId} inside the time lapse");
                TopUp(new[]{("gems",InstantGemTopUp)});
                var id=City(character).TryGetValue(type,out var b) && b.Level==level-1?b.Id:throw new InvalidDataException($"Building {type} L{level-1} absent");
                var upgrade=cities.Begin(account,character,id,true,false);
                if(upgrade is not {Success:true,Job:{State:"completed"} job})throw new InvalidDataException($"Instant item-cost upgrade {type}->{level} refused: {upgrade.Reason}");
                steps.Add(new{store="city-upgrade-instant",jobId=job.Id,type,level,building=id,item=itemCost.ItemId,itemCount=itemCost.Count,durationMs=job.Duration,completedMs=job.Due});
            }
            else if(level==1)
            {
                ConstructionResult? started=null;
                foreach(var (x,y) in Candidates(type))
                {
                    if(!Free(type,x,y))continue;
                    started=constructions.Begin(account,character,type,x,y,false,false);
                    if(started.Success)break;
                    if(started.Reason is not ("occupied-building-position" or "invalid-building-position"))
                        throw new InvalidDataException($"Construction {type} refused: {started.Reason}");
                }
                if(started is not {Success:true,Job:{} job})throw new InvalidDataException($"No free position for type {type}");
                clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
                if(constructions.AdvanceDue()!=1)throw new InvalidDataException($"Construction {type} did not complete");
                steps.Add(new{store="construction",jobId=job.Id,type,level,building=job.Building,job.X,job.Y,durationMs=job.Duration,completedMs=job.Due});
            }
            else
            {
                var id=City(character).TryGetValue(type,out var b) && b.Level==level-1?b.Id:throw new InvalidDataException($"Building {type} L{level-1} absent");
                var upgrade=cities.Begin(account,character,id,false,false);
                if(upgrade is not {Success:true,Job:{} job})throw new InvalidDataException($"Upgrade {type}->{level} refused: {upgrade.Reason}");
                clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(job.Deadline);
                if(cities.AdvanceDue()!=1)throw new InvalidDataException($"Upgrade {type}->{level} did not complete");
                steps.Add(new{store="city-upgrade",jobId=job.Id,type,level,building=id,durationMs=job.Duration,completedMs=job.Deadline});
            }
            if(City(character).GetValueOrDefault(type).Level!=level)throw new InvalidDataException($"Building {type} not at level {level}");
        }

        // Explicit test research through the regular research path: ResearchTaskStore.Start (costs,
        // prerequisites, Academy level, single slot, local research speed) and the durable completion
        // worker with the technique power observer, each at its original deadline.
        var researched=new List<object>();
        if(researchPlan.Count>0)
        {
            if(Sql("SELECT count(*) FROM durable_jobs WHERE completed_ms IS NULL AND character_id<>$1",character) is not 0L)
                throw new InvalidDataException("Other characters have open durable jobs; the shared completion worker must not touch them");
            using var research=new Rok.Persistence.ResearchTaskStore(connection,techniqueRules!,clock);
            using var tasks=new Rok.Persistence.DurableTaskStore(connection,power.ObserveTechniqueCompletion);
            foreach(var row in researchPlan)
            {
                TopUp(new[]{("food",row.Costs.Food),("wood",row.Costs.Wood),("stone",row.Costs.Stone),("gold",row.Costs.Coin)});
                var started=research.Start(account,character,row.Type.ToString(CultureInfo.InvariantCulture));
                if(started is not {Success:true,Research:{} job} || job.ToLevel!=row.Level)
                    throw new InvalidDataException($"Research {row.Type} L{row.Level} refused: {started.Code}");
                clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(job.DueMs);
                if(tasks.AdvanceDue(job.DueMs)!=1)throw new InvalidDataException($"Research {row.Type} L{row.Level} did not complete");
                researched.Add(new{type=row.Type,level=row.Level,researchId=job.Id,durationMs=job.CostMs,completedMs=job.DueMs});
            }
        }

        // Explicit test troops through the regular training/claim path.
        var trained=new List<object>();
        if(infantry>0)
        {
            using var trainer=training(clock);
            var barracks=Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='9' AND coalesce(state,1)=1 ORDER BY level DESC,id LIMIT 1",character) as string
                ??throw new InvalidDataException("Completed barracks required for test troops");
            long remaining=infantry,batch=infantry;
            while(remaining>0)
            {
                var count=Math.Min(batch,remaining);
                TopUp(new[]{("food",count*1000),("wood",count*1000),("stone",count*1000),("gold",count*1000)});
                var begun=trainer.Begin(account,character,barracks,1,count,false,false);
                if(!begun.Success && begun.Reason=="training-count-limit" && batch>1){batch=Math.Max(1,batch/2);continue;}
                if(begun is not {Success:true,Job:{} job})throw new InvalidDataException("Test troop training refused: "+begun.Reason);
                clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
                trainer.AdvanceDue();
                var claimed=trainer.Claim(account,character,barracks);
                if(!claimed.Success || claimed.Replayed)throw new InvalidDataException("Test troop claim failed: "+claimed.Reason);
                trained.Add(new{jobId=job.Id,count,durationMs=job.Total});remaining-=count;
            }
        }
        // -FixturePvp: the opponent (B) trains its test infantry through the same regular training/claim path inside the
        // time lapse; its own costs are topped up where short and ALL its food/wood/stone/gold are restored afterwards.
        var opponentTrained=new List<object>();
        var opponentTopUps=new Dictionary<string,long>(StringComparer.Ordinal);
        Dictionary<string,long>? opponentOriginal=null;
        long opponentT1Before=0;
        if(pvpMode.Length>0)
        {
            opponentOriginal=Kinds.Append("gems").ToDictionary(k=>k,k=>BalanceOf(reference,k));
            opponentT1Before=Convert.ToInt64(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",reference),CultureInfo.InvariantCulture);
            using var trainer=training(clock);
            var barracks=Sql("SELECT id FROM buildings WHERE character_id=$1 AND kind='9' AND coalesce(state,1)=1 ORDER BY level DESC,id LIMIT 1",reference) as string
                ??throw new InvalidDataException("-FixturePvp opponent needs a completed barracks");
            long remaining=pvpInfantry,batch=pvpInfantry;
            while(remaining>0)
            {
                var count=Math.Min(batch,remaining);
                foreach(var kind in Kinds)
                {
                    var have=BalanceOf(reference,kind);var need=count*1000;if(have>=need)continue;
                    Exec("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",reference,kind,need);
                    opponentTopUps[kind]=opponentTopUps.GetValueOrDefault(kind)+need-have;
                }
                var begun=trainer.Begin(opponentAccount,reference,barracks,1,count,false,false);
                if(!begun.Success && begun.Reason=="training-count-limit" && batch>1){batch=Math.Max(1,batch/2);continue;}
                if(begun is not {Success:true,Job:{} job})throw new InvalidDataException("Opponent test troop training refused: "+begun.Reason);
                clock.Now=DateTimeOffset.FromUnixTimeMilliseconds(job.Due);
                trainer.AdvanceDue();
                var claimed=trainer.Claim(opponentAccount,reference,barracks);
                if(!claimed.Success || claimed.Replayed)throw new InvalidDataException("Opponent test troop claim failed: "+claimed.Reason);
                opponentTrained.Add(new{jobId=job.Id,count,durationMs=job.Total});remaining-=count;
            }
            foreach(var kind in Kinds)Exec("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",reference,kind,opponentOriginal[kind]);
            if(RunningOf(reference)!=0)throw new InvalidDataException("Opponent training left a running job");
        }
        if(clock.Now>DateTimeOffset.UtcNow)throw new InvalidDataException("Time lapse passed the real clock");
        var commanderOps=commanderMode.Length==0?new List<object>():PrepareCommander(data,commanders!,account,character,commanderMode,commanderHero);

        // Test balances: original resources back, gems as requested (-1 keeps them).
        var finalBalances=Kinds.ToDictionary(k=>k,k=>original[k]);
        finalBalances["gems"]=gems>=0?gems:original["gems"];
        // Preset equipment: forging costs original Coin (gold); same explicit test gold as --local-equipment-fixture.
        if(preset=="equipment")finalBalances["gold"]=Math.Max(original["gold"],LocalEquipmentComponentChecks.FixtureGold);
        // -FixtureResources n: explicit test balance (training T3-T5 costs gold), never a reward.
        foreach(var kind in Kinds)finalBalances[kind]=Math.Max(finalBalances[kind],resourceFloor);
        // -FixturePvp plunder: the defender (A) holds exactly the storage protection of its Storehouse level plus pvpLoot per
        // resource, so a won attack plunders exactly pvpLoot each (local-pvp-v1 plunder rule, as long as the survivors' load suffices).
        long[] pvpProtection=[0,0,0,0];var pvpStorageLevel=0;
        if(pvpMode.Length>0)
        {
            pvpStorageLevel=City(character).GetValueOrDefault(LocalPvpRules.BuildingStorage).Level;
            pvpProtection=LocalPvpRules.ProtectedAt(LocalPvpRules.ReadStorageProtection(tables!),pvpStorageLevel);
            for(var r=0;r<4;r++)finalBalances[Kinds[r]]=checked(pvpProtection[r]+pvpLoot);
        }
        // Preset hall25: explicit test balances for the original City Hall 25 row plus a margin for Castle 2/3.
        if(preset=="hall25")
            foreach(var (kind,column) in Costs)finalBalances[kind]=Math.Max(original[kind],checked(cityRules.Row(1,25)[column].GetInt64()+Hall25Margin));
        // -FixtureUpgradeItems: the next item-cost row of each target; resources cover all of them at once (plus a margin).
        var upgradeRows=new List<(int Type,string Building,int Level,Dictionary<string,JsonElement> Next,(int ItemId,long Count) Cost)>();
        if(upgradeItems)
        {
            var reached=City(character);
            foreach(var (type,_) in UpgradeItemTargets)
            {
                var (id,level)=reached.TryGetValue(type,out var b)?b:throw new InvalidDataException($"Upgrade-item target {type} absent after the plan");
                var next=cityRules.Row(type,level+1);
                upgradeRows.Add((type,id,level,next,CityUpgradeStore.RowItemCost(next)??throw new InvalidDataException($"Type {type} L{level+1} has no item cost")));
            }
            foreach(var (kind,column) in Costs)
                finalBalances[kind]=Math.Max(finalBalances[kind],checked(upgradeRows.Sum(r=>r.Next[column].GetInt64())+UpgradeItemMargin));
        }
        foreach(var (kind,amount) in finalBalances)Exec("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind=$2",character,kind,amount);

        // Explicit equipment test allocation through the regular equipment store (inventory continuation,
        // one ledger row in local_equipment_ops, operation explicit-test-allocation); never a reward.
        object? equipmentAllocation=null;
        if(preset=="equipment")
        {
            var smithy=City(character).TryGetValue(smithyType,out var built) && built.Level>=1?built.Id:throw new InvalidDataException("Smithy absent after the plan");
            var granted=equipment!.GrantTestItems(account,character,"explicit-equipment-fixture-items",LocalEquipmentComponentChecks.FixtureItems);
            if(granted.ItemEventId<=0)throw new InvalidDataException("Equipment test allocation was not committed");
            // Talent-conversion page (EquipmentChangeTalent): one legendary weapon 20134 with the archer tree (2).
            var talentWeapon=equipment.GrantTestEquipment(account,character,"explicit-equipment-fixture-talent-weapon",EquipmentFixtureTalentWeapon,EquipmentFixtureTalentTree);
            equipmentAllocation=new{purpose="explicit-equipment-test-fixture",earnedReward=false,gameplayGrantAccepted=false,smithy,smithyType,
                talentWeapon=new{cfg=EquipmentFixtureTalentWeapon,tree=EquipmentFixtureTalentTree,id=talentWeapon.Ack["EquipId"]?.GetValue<string>(),operationKey=talentWeapon.OperationKey},
                gold=finalBalances["gold"],items=LocalEquipmentComponentChecks.FixtureItems.Select(g=>new{id=g.Key,count=g.Value}),
                operationKey=granted.OperationKey,itemEventId=granted.ItemEventId};
        }

        // Preset hall25: marked test items through the regular commander test allocation (inventory continuation,
        // ledger local_commander_ops, operation explicit-test-allocation); never a reward.
        object? hall25Allocation=null;
        if(preset=="hall25")
        {
            var granted=commanders!.GrantTestItems(account,character,"explicit-hall25-fixture-items",Hall25Items);
            if(granted.ItemEventId<=0)throw new InvalidDataException("Hall 25 test allocation was not committed");
            var next=cityRules.Row(1,25);
            hall25Allocation=new{purpose="explicit-hall25-test-fixture",earnedReward=false,gameplayGrantAccepted=false,
                items=Hall25Items.Select(g=>new{id=g.Key,count=g.Value}),operationKey=granted.OperationKey,itemEventId=granted.ItemEventId,
                nextHallRow=new{id=next["ID"].GetInt32(),item=next["ItemType1"].GetInt32(),itemCount=next["ItemCnt1"].GetInt64(),
                    food=next["Food"].GetInt64(),wood=next["Wood"].GetInt64(),stone=next["Stone"].GetInt64(),gold=next["Coin"].GetInt64(),
                    seconds=next["BuildingTime"].GetInt64()}};
        }

        // -FixtureUpgradeItems: exactly the items of each next row through the regular commander test allocation
        // (inventory continuation, ledger local_commander_ops); items the hall25 allocation already holds are not doubled.
        object? upgradeAllocation=null;
        if(upgradeItems)
        {
            var need=new SortedDictionary<int,long>();
            foreach(var r in upgradeRows)need[r.Cost.ItemId]=need.GetValueOrDefault(r.Cost.ItemId)+r.Cost.Count;
            var grant=need.ToDictionary(n=>n.Key,n=>n.Value-(preset=="hall25"?Hall25Items.GetValueOrDefault(n.Key):0)).Where(n=>n.Value>0).ToDictionary(n=>n.Key,n=>n.Value);
            var granted=grant.Count>0?commanders!.GrantTestItems(account,character,"explicit-upgrade-items-fixture-items",grant):null;
            if(granted is {ItemEventId:<=0})throw new InvalidDataException("Upgrade-item test allocation was not committed");
            foreach(var (item,count) in need)
                if(Convert.ToInt64(Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item),CultureInfo.InvariantCulture)<count)
                    throw new InvalidDataException($"Upgrade-item fixture: item {item} below {count}");
            upgradeAllocation=new{purpose="explicit-upgrade-items-test-fixture",earnedReward=false,gameplayGrantAccepted=false,
                items=grant.OrderBy(g=>g.Key).Select(g=>new{id=g.Key,count=g.Value}),required=need.Select(n=>new{id=n.Key,count=n.Value}),
                operationKey=granted?.OperationKey,itemEventId=granted?.ItemEventId,
                targets=upgradeRows.Select(r=>new{type=r.Type,building=r.Building,level=r.Level,nextRow=r.Next["ID"].GetInt32(),toLevel=r.Level+1,
                    item=r.Cost.ItemId,itemCount=r.Cost.Count,food=r.Next["Food"].GetInt64(),wood=r.Next["Wood"].GetInt64(),stone=r.Next["Stone"].GetInt64(),
                    gold=r.Next["Coin"].GetInt64(),seconds=r.Next["BuildingTime"].GetInt64()})};
        }

        // -FixtureWarBooks: marked items through the regular commander test allocation, war books through the war-book store
        // (regular draw, ledger local_commander_ops operation explicit-test-allocation); never a reward.
        object? warBookAllocation=null;object? combatBonusAllocation=null;
        if(warBooks)
        {
            var books=LocalWarBookStore.Current!;
            var items=commanders!.GrantTestItems(account,character,"explicit-war-book-fixture-items",WarBookFixtureItems);
            if(items.ItemEventId<=0)throw new InvalidDataException("War-book test item allocation was not committed");
            // local-warbook-rest-v1 (formation.warBookRest): type converters 64001 (Bogenformation slot 1) / 64000 (any slot),
            // travel tickets 8329, compasses 4274 (gacha, server side only).
            if(LocalWarBookRest.Current is not null)
            {
                commanders.GrantTestItems(account,character,"explicit-war-book-rest-fixture-items",WarBookRestFixtureItems);
                var restBooks=books.GrantTestBooks(account,character,"explicit-war-book-rest-fixture-books",WarBookRestFixtureBooks,exclusiveAffix:true);
                if(restBooks.Ack["Books"]!.AsArray().Count!=WarBookRestFixtureBooks.Length)throw new InvalidDataException("War-book rest test allocation incomplete");
            }
            var created=books.GrantTestBooks(account,character,"explicit-war-book-fixture-books",WarBookFixtureBooks);
            var ids=created.Ack["Books"]!.AsArray().Select(b=>(string)b!["Id"]!).ToArray();
            if(ids.Length!=WarBookFixtureBooks.Length)throw new InvalidDataException("War-book test allocation incomplete");
            warBookAllocation=new{purpose="explicit-war-book-test-fixture",earnedReward=false,gameplayGrantAccepted=false,revision=LocalWarBookRules.Revision,
                items=WarBookFixtureItems.Select(g=>new{id=g.Key,count=g.Value}),itemOperationKey=items.OperationKey,itemEventId=items.ItemEventId,
                books=ids,booksOperationKey=created.OperationKey};
            if(combatBonus)
            {
                // Highest-quality fixture book per slot (formation_warbook.Type = slot), equipped through the regular command.
                var slots=ids.Select(id=>(Id:id,Book:books.Rules.Config(id))).Where(b=>b.Book.Formation==CombatBonusFormation)
                    .GroupBy(b=>b.Book.Type).OrderBy(g=>g.Key).Select(g=>(Slot:g.Key,WarBookId:g.OrderByDescending(b=>b.Book.Quality).First().Id)).ToArray();
                if(slots.Length!=LocalWarBookRules.Slots)throw new InvalidDataException("-FixtureCombatBonus needs one fixture war book per slot");
                var set=books.SetFormation(account,character,"explicit-combat-bonus-fixture-formation",LocalHeroKvk.KvkState,commanderHero,CombatBonusFormation,slots,activate:true);
                using var heroDb=data.OpenConnection();
                var bonus=new LocalFormationCombat(books.Formation).Read(heroDb,null,character,commanderHero);
                if(bonus.Formation!=CombatBonusFormation || bonus.WarBooks!=LocalWarBookRules.Slots)throw new InvalidDataException("-FixtureCombatBonus formation not stored on the commander");
                combatBonusAllocation=new{purpose="explicit-combat-bonus-test-fixture",earnedReward=false,gameplayGrantAccepted=false,revision=LocalFormationCombat.Revision,
                    heroId=commanderHero,formation=CombatBonusFormation,slots=slots.Select(s=>new{slot=s.Slot,warBook=s.WarBookId}),operationKey=set.OperationKey,
                    bonus=new{attributes=bonus.Attributes.OrderBy(a=>a.Key).ToDictionary(a=>a.Key.ToString(CultureInfo.InvariantCulture),a=>a.Value),
                        damageDealt=bonus.DamageDealt,damageTaken=bonus.DamageTaken}};
            }
        }

        // -FixtureDispatch: Formation level check, commanders composed from marked sculptures and prepared through the regular
        // commander operations (PrepareCommander awaken-ready per hero, one hero awakened), marked AP items; never a reward.
        object? dispatchAllocation=null;
        if(dispatch)
        {
            var formationLevel=City(character).TryGetValue(46,out var formationBuilding)?formationBuilding.Level:0;
            if(formationLevel<DispatchFormationLevel)throw new InvalidDataException($"Formation building L{formationLevel} below {DispatchFormationLevel} after the plan");
            var dispatchOps=new List<object>();
            foreach(var hero in DispatchFixtureHeroes)
            {
                bool Owned()
                {
                    using var db=data.OpenConnection();
                    using var c=new NpgsqlCommand("""
                        SELECT EXISTS(SELECT 1 FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2)
                            OR EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND hero_id=$2)
                        """,db);
                    c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(hero);
                    return c.ExecuteScalar() is true;
                }
                if(!Owned())
                {
                    var piece=commanders!.Rules.Pieces.Values.Where(p=>p.HeroId==hero && p.FusionNum>0).OrderBy(p=>p.Id).FirstOrDefault()
                        ??throw new InvalidDataException("Dispatch fixture hero without sculptures: "+hero);
                    var pieces=commanders.GrantTestItems(account,character,$"fixture-dispatch-{hero}-pieces",new Dictionary<int,long>{[piece.Id]=piece.FusionNum});
                    var composed=commanders.Compose(account,character,$"fixture-dispatch-{hero}-compose",piece.Id);
                    dispatchOps.Add(new{hero,operation=composed.Operation,key=composed.OperationKey,piece=piece.Id,count=piece.FusionNum,itemEventId=pieces.ItemEventId});
                }
                dispatchOps.Add(new{hero,prepared=PrepareCommander(data,commanders!,account,character,"awaken-ready",hero,$"fixture-dispatch-{hero}")});
            }
            {
                // Last skill level and the awakening of one commander (awake conditions); same operations as the client.
                var rules=commanders!.Rules;var own=rules.Hero(DispatchAwakenedHero,1).PieceId;
                var skill=commanders.UpgradeSkill(account,character,$"fixture-dispatch-{DispatchAwakenedHero}-last-skill",DispatchAwakenedHero,own);
                var awake=commanders.Awaken(account,character,$"fixture-dispatch-{DispatchAwakenedHero}-awake",DispatchAwakenedHero);
                dispatchOps.Add(new{hero=DispatchAwakenedHero,skill=skill.OperationKey,awake=awake.OperationKey});
            }
            var apItems=commanders.GrantTestItems(account,character,"explicit-dispatch-fixture-items",DispatchFixtureItems);
            if(apItems.ItemEventId<=0)throw new InvalidDataException("Dispatch test item allocation was not committed");
            dispatchAllocation=new{purpose="explicit-dispatch-test-fixture",earnedReward=false,gameplayGrantAccepted=false,revision=LocalFormationDispatchRules.Revision,
                formationLevel=City(character)[46].Level,heroes=DispatchFixtureHeroes,awakened=DispatchAwakenedHero,
                items=DispatchFixtureItems.Select(g=>new{id=g.Key,count=g.Value}),itemOperationKey=apItems.OperationKey,itemEventId=apItems.ItemEventId,operations=dispatchOps};
        }

        // -FixtureHeroSkin: commander 148 through the regular sculpture compose, hero skin 100201 unlocked through the skin store.
        object? heroSkinAllocation=null;
        if(heroSkin)
        {
            bool Owned()
            {
                using var db=data.OpenConnection();
                using var c=new NpgsqlCommand("""
                    SELECT EXISTS(SELECT 1 FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2)
                        OR EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND hero_id=$2)
                    """,db);
                c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(HeroSkinFixtureHero);
                return c.ExecuteScalar() is true;
            }
            object? composedOp=null;
            if(!Owned())
            {
                var piece=commanders!.Rules.Pieces.Values.Where(p=>p.HeroId==HeroSkinFixtureHero && p.FusionNum>0).OrderBy(p=>p.Id).FirstOrDefault()
                    ??throw new InvalidDataException("Hero-skin fixture hero without sculptures: "+HeroSkinFixtureHero);
                var pieces=commanders.GrantTestItems(account,character,$"fixture-heroskin-{HeroSkinFixtureHero}-pieces",new Dictionary<int,long>{[piece.Id]=piece.FusionNum});
                var composed=commanders.Compose(account,character,$"fixture-heroskin-{HeroSkinFixtureHero}-compose",piece.Id);
                composedOp=new{operation=composed.Operation,key=composed.OperationKey,piece=piece.Id,count=piece.FusionNum,itemEventId=pieces.ItemEventId};
            }
            if(!Owned())throw new InvalidDataException("Hero-skin fixture commander not owned after compose");
            var skinId=skinStore!.GrantTestSkin(character,HeroSkinFixtureItem);
            if(skinStore.Rules.HeroOfSkin.GetValueOrDefault(skinId)!=HeroSkinFixtureHero)throw new InvalidDataException("Hero skin "+skinId+" not bound to hero "+HeroSkinFixtureHero);
            heroSkinAllocation=new{purpose="explicit-hero-skin-test-fixture",earnedReward=false,gameplayGrantAccepted=false,revision=LocalCitySkinRest.Revision,
                hero=HeroSkinFixtureHero,item=HeroSkinFixtureItem,skin=skinId,compose=composedOp};
        }

        // -FixtureItems all: marked test items of every usable category through the regular commander test
        // allocation (inventory continuation, ledger local_commander_ops); never a reward.
        object? itemAllocation=null;
        if(itemMode is "all" or "buffs" or "shop2")
        {
            var granted=commanders!.GrantTestItems(account,character,itemMode=="all"?"explicit-item-fixture-items":itemMode=="shop2"?"explicit-item-fixture-shop2":"explicit-item-fixture-buffs",
                itemMode=="all"?ItemFixtureAll:itemMode=="shop2"?ItemFixtureShop2:ItemFixtureBuffs);
            if(granted.ItemEventId<=0)throw new InvalidDataException("Item test allocation was not committed");
            itemAllocation=new{purpose="explicit-item-test-fixture",earnedReward=false,gameplayGrantAccepted=false,mode=itemMode,
                items=(itemMode=="all"?ItemFixtureAll:itemMode=="shop2"?ItemFixtureShop2:ItemFixtureBuffs).Select(g=>new{id=g.Key,count=g.Value}),operationKey=granted.OperationKey,itemEventId=granted.ItemEventId};
        }

        // -FixturePvp plunder: peace shield items for the opponent (regular commander test allocation, inventory continuation,
        // ledger local_commander_ops) and both castles one minimum castle distance apart (local-world-placement-v1 checks).
        object? pvpSetup=null;
        if(pvpMode=="plunder")
        {
            var granted=commanders!.GrantTestItems(opponentAccount,reference,"explicit-pvp-fixture-items",PvpShieldItems);
            if(granted.ItemEventId<=0)throw new InvalidDataException("PvP shield test allocation was not committed");
            foreach(var (item,count) in PvpShieldItems)
                if(Convert.ToInt64(Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=$2",reference,item),CultureInfo.InvariantCulture)<count)
                    throw new InvalidDataException($"PvP fixture: opponent item {item} below {count}");
            object? defenderShield=null;
            if(pvpDefenderShield)
            {
                var own=commanders!.GrantTestItems(account,character,"explicit-pvp-fixture-defender-items",PvpShieldItems);
                if(own.ItemEventId<=0)throw new InvalidDataException("PvP defender shield test allocation was not committed");
                foreach(var (item,count) in PvpShieldItems)
                    if(Convert.ToInt64(Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item),CultureInfo.InvariantCulture)<count)
                        throw new InvalidDataException($"PvP fixture: defender item {item} below {count}");
                defenderShield=new{items=PvpShieldItems.Select(g=>new{id=g.Key,count=g.Value}),operationKey=own.OperationKey,itemEventId=own.ItemEventId};
            }
            var castles=PlacePvpCastles(data,placement!,character,reference);
            var opponentT1=Convert.ToInt64(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",reference),CultureInfo.InvariantCulture);
            if(opponentT1!=opponentT1Before+pvpInfantry)throw new InvalidDataException("Opponent T1 infantry stock differs after the test training");
            if(Kinds.Any(k=>BalanceOf(reference,k)!=opponentOriginal![k]))throw new InvalidDataException("Opponent resources not restored");
            pvpSetup=new{mode=pvpMode,purpose="explicit-pvp-test-fixture",earnedReward=false,gameplayGrantAccepted=false,
                attacker=new{character=reference,account=opponentAccount,t1Before=opponentT1Before,t1After=opponentT1,trained=opponentTrained,temporaryTopUps=opponentTopUps,
                    resourcesRestored=opponentOriginal,items=PvpShieldItems.Select(g=>new{id=g.Key,count=g.Value}),operationKey=granted.OperationKey,itemEventId=granted.ItemEventId},
                defender=new{character,account,shield=defenderShield,storageLevel=pvpStorageLevel,protection=pvpProtection,loot=pvpLoot,
                    balances=Kinds.ToDictionary(k=>k,k=>finalBalances[k]),t1=Convert.ToInt64(Sql("SELECT coalesce(sum(unit_count),0)::bigint FROM armies WHERE character_id=$1 AND unit_id=1",character),CultureInfo.InvariantCulture)},
                castles,
                itemEventId=granted.ItemEventId,opponent=new{character=reference,account=opponentAccount}};
        }

        // -FixtureScout anti: A's test items (regular commander test allocation, inventory continuation), gold floor for both,
        // castles one minimum castle distance apart (same placement as -FixturePvp). Explicit test setup, never a reward.
        object? scoutSetup=null;
        if(scoutMode=="anti")
        {
            var granted=commanders!.GrantTestItems(account,character,"explicit-scout-fixture-items",ScoutFixtureItems);
            if(granted.ItemEventId<=0)throw new InvalidDataException("Scout test allocation was not committed");
            foreach(var (item,count) in ScoutFixtureItems)
                if(Convert.ToInt64(Sql("SELECT coalesce(sum(item_count),0)::bigint FROM native_item_state WHERE character_id=$1 AND item_id=$2",character,item),CultureInfo.InvariantCulture)<count)
                    throw new InvalidDataException($"Scout fixture: item {item} below {count}");
            var goldBefore=new[]{character,reference}.ToDictionary(c=>c,c=>BalanceOf(c,"gold"));
            foreach(var c in new[]{character,reference})Exec("UPDATE resources SET amount=greatest(amount,$2) WHERE character_id=$1 AND kind='gold'",c,ScoutFixtureGold);
            var castles=PlacePvpCastles(data,placement!,character,reference);
            scoutSetup=new{mode=scoutMode,purpose="explicit-scout-test-fixture",earnedReward=false,gameplayGrantAccepted=false,
                target=new{character,account,items=ScoutFixtureItems.Select(g=>new{id=g.Key,count=g.Value}),operationKey=granted.OperationKey,itemEventId=granted.ItemEventId},
                scout=new{character=reference},goldFloor=ScoutFixtureGold,goldBefore,goldAfter=new[]{character,reference}.ToDictionary(c=>c,c=>BalanceOf(c,"gold")),castles,
                requires="scripts/new-world2-rules.py (scouts on; scouts.targets from config/local-game-rules.json)"};
        }

        if(Running()!=0)throw new InvalidDataException("Fixture left a running job");
        var after=City(character);
        if(after.GetValueOrDefault(1).Level!=hallTarget)throw new InvalidDataException("City Hall target missing");
        var powerAfter=power.Read(account,character); // throws when the observed peak is inconsistent
        object? fogSetup=null;
        if(fogMode=="closed")
        {
            if(after.GetValueOrDefault(ScoutCampType).Level<1)throw new InvalidDataException("Scout camp missing after the fixture");
            var reset=Sql("SELECT to_regclass('public.local_fog_rasters') IS NOT NULL") is true
                ?Convert.ToInt64(Sql("WITH d AS (DELETE FROM local_fog_rasters WHERE character_id=$1 RETURNING 1) SELECT count(*) FROM d",character),CultureInfo.InvariantCulture):0L;
            fogSetup=new{mode=fogMode,purpose="explicit-test-setup",scoutCampType=ScoutCampType,scoutCampLevel=after[ScoutCampType].Level,rasterRowsReset=reset,
                requires="scouts.enabled and scouts.fog.closed (scripts/new-world2-rules.py); the server creates the closed raster at the first ApiFogReq"};
        }
        object? guides=null;
        if(guideMode=="alliance")
        {
            var everyone=new List<(long Account,long Character)>();
            using(var db=data.OpenConnection())
            using(var c=new NpgsqlCommand("SELECT account_id,id FROM characters WHERE civilization<>0 ORDER BY id",db))
            using(var r=c.ExecuteReader())while(r.Read())everyone.Add((r.GetInt64(0),r.GetInt64(1)));
            guides=new{mode=guideMode,purpose="explicit-test-setup",earnedReward=false,key=TriggerTutorialStateKey,keys=AllianceGuideKeys,
                characters=MarkGuidesFinished(connection,everyone,AllianceGuideKeys,LocalClientRules.Values!.MaxValueBytes)};
        }
        // Optional -FixtureAlliance <abbr> (docs/local-rules/multiplayer-fixture.md): A founds an open alliance "<abbr> Testbund"
        // through the regular alliance store (local-alliance-v1 Create: CreateGems paid from A's gems) and B joins it through
        // Apply (open alliance = direct join, rank R1). No raw game-state SQL; the client sees it at the next login.
        object? allianceSetup=null;
        if(allianceAbbr.Length>0)
        {
            var store=alliances!;
            var opponent=Sql("SELECT account_id FROM characters WHERE id=$1",reference) as long? ?? throw new InvalidDataException("-FixtureAlliance member B (layout reference character) absent");
            var name=allianceAbbr+" Testbund";
            var created=store.Create(account,character,name,allianceAbbr,AllianceFixtureLogo,AllianceFixtureLang,"Testbund (Fixture)",true,AllianceFixtureColor,0);
            if(created.Code!=LocalAllianceCodes.Ok)throw new InvalidDataException($"-FixtureAlliance: create refused with {created.Code}");
            var joined=store.Apply(opponent,reference,created.AllianceId,false);
            if(joined.Code!=LocalAllianceCodes.Ok)throw new InvalidDataException($"-FixtureAlliance: join of B refused with {joined.Code}");
            var members=store.Members(created.AllianceId);
            if(members.Length!=2 || members.Single(m=>m.Character==character).Grade!=6 || members.Single(m=>m.Character==reference).Grade!=1)
                throw new InvalidDataException("-FixtureAlliance: unexpected members after create/join");
            allianceSetup=new{purpose="explicit-test-setup",rule="local-alliance-v1 Create + Apply (open alliance)",allianceId=created.AllianceId,name,abbr=allianceAbbr,
                logo=AllianceFixtureLogo,open=true,leader=character,member=reference,memberAccount=opponent,memberGrade=1,gemsPaidByLeader=store.Rules.CreateGems};
        }
        var buildings=new List<object>();
        using(var db=data.OpenConnection())
        using(var c=new NpgsqlCommand("SELECT id,kind,level,coalesce(state,1),coalesce(x,0),coalesce(y,0) FROM buildings WHERE character_id=$1 ORDER BY kind,id",db))
        {
            c.Parameters.AddWithValue(character);using var r=c.ExecuteReader();
            while(r.Read())buildings.Add(new{id=r.GetString(0),kind=r.GetString(1),level=r.GetInt32(2),state=r.GetInt32(3),x=r.GetInt32(4),y=r.GetInt32(5)});
        }
        var result=new
        {
            purpose="explicit-multiplayer-test-fixture",fixturePrepared=true,earnedReward=false,gameplayGrantAccepted=false,nativeClientAccepted=false,
            preset,character,account,layoutReferenceCharacter=reference,hallTarget,extraTypes,equipmentAllocation,hall25Allocation,upgradeAllocation,warBookAllocation,combatBonusAllocation,dispatchAllocation,heroSkinAllocation,itemAllocation,trainingBuildings,fog=fogSetup,guides,alliance=allianceSetup,
            pvp=pvpSetup,scout=scoutSetup,
            timeLapse=new{startMs=startedAt.ToUnixTimeMilliseconds(),endMs=clock.Now.ToUnixTimeMilliseconds(),realStartMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()},
            steps,trainedInfantry=trained,
            research=new{targets=researchTargets.Select(t=>new{type=t.Type,level=t.Level}),academyNeed,completed=researched},
            commander=new{mode=commanderMode,heroId=commanderHero,purpose="explicit-test-allocation",earnedReward=false,operations=commanderOps},
            temporaryTopUps=grants,originalBalances=original,finalBalances,
            powerBefore,powerAfter,buildings,
            levelsBefore=before.OrderBy(p=>p.Key).ToDictionary(p=>p.Key.ToString(CultureInfo.InvariantCulture),p=>p.Value.Level),
            levelsAfter=after.OrderBy(p=>p.Key).ToDictionary(p=>p.Key.ToString(CultureInfo.InvariantCulture),p=>p.Value.Level)
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(output))!);
        using(var file=new FileStream(output,FileMode.CreateNew))JsonSerializer.Serialize(file,result,new JsonSerializerOptions{WriteIndented=true});
        Console.WriteLine($"MULTIPLAYER_FIXTURE preset={preset} character={character} hall={hallTarget} steps={plan.Count} infantry={infantry} research={researched.Count} commander={(commanderMode.Length>0?commanderMode:"-")} items={(itemMode.Length>0?itemMode:"-")} upgradeItems={(upgradeItems?"1":"-")} warBooks={(warBooks?"1":"-")} combatBonus={(combatBonus?"1":"-")} dispatch={(dispatch?"1":"-")} guides={(guideMode.Length>0?guideMode:"-")} power={powerBefore.Total}->{powerAfter.Total}");
    }

    // -FixtureGuides alliance (docs/local-rules/multiplayer-fixture.md): KV key and trigger tutorial names of the
    // original client. TutorialMgr_Trigger.SaveTriggerTutorialState stores TutorialData.TriggerTutorialState as JSON
    // under "TriggerTutorialState" (8037); TriggerTutorialFinished(name) is state[name]==true without a positive
    // state[name.."_step"]. UIObjectAllianceMainPage starts first_enter_alliancecenter (and, on close, the
    // relocation guide AllianceData.FirstCloseAllianceCenter = first_close_alliancecenter[_new]) only while unfinished;
    // MapHudPanel starts first_select_alliancecenter, MapPopupMgr the first_click_alliance_* hints.
    internal const string TriggerTutorialStateKey="TriggerTutorialState";
    // -FixtureAlliance: banner/language/colour exactly as the original client sent them when founding an alliance
    // (restkvk-2c-001: Logo "8_7_39_3", Lang 4, Color 7).
    internal const string AllianceFixtureLogo="8_7_39_3";
    internal const int AllianceFixtureLang=4,AllianceFixtureColor=7;
    internal static readonly string[] AllianceGuideKeys=["first_select_alliancecenter","first_enter_alliancecenter",
        "first_close_alliancecenter","first_close_alliancecenter_new","first_click_alliance_res","first_click_alliance_fortress",
        "first_click_alliance_flag"];

    // Client UI state only (no game state): merges the keys as true into each character's stored
    // TriggerTutorialState through the regular client-value store; existing keys are kept, positive
    // "<key>_step" resume markers of these keys are removed. Idempotent.
    internal static List<object> MarkGuidesFinished(string connection,IEnumerable<(long Account,long Character)> characters,
        IReadOnlyList<string> keys,int maxValueBytes)
    {
        var rows=new List<object>();
        foreach(var (account,character) in characters)
        {
            using var store=new PostgresNativeGameStore(connection,account,character);
            var stored=store.ClientValue(PostgresNativeGameStore.ClientStringValue,TriggerTutorialStateKey);
            var state=stored is { Length:>0 }
                ?JsonNode.Parse(stored) as JsonObject??throw new InvalidDataException($"Stored {TriggerTutorialStateKey} of character {character} is not a JSON object")
                :new JsonObject();
            var added=new List<string>();
            foreach(var key in keys)
            {
                if(state[key] is not JsonValue v || !v.TryGetValue<bool>(out var done) || !done){state[key]=true;added.Add(key);}
                state.Remove(key+"_step");
            }
            var bytes=System.Text.Encoding.UTF8.GetBytes(state.ToJsonString());
            if(bytes.Length>maxValueBytes)throw new InvalidDataException($"{TriggerTutorialStateKey} of character {character} exceeds clientValues.maxValueBytes");
            store.SaveClientValue(PostgresNativeGameStore.ClientStringValue,TriggerTutorialStateKey,bytes);
            rows.Add(new{character,account,added,valueBytes=bytes.Length});
        }
        return rows;
    }

    // Explicit commander test credit (ROK_MULTIPLAYER_FIXTURE_COMMANDER), never a reward: "items" grants
    // marked test items through LocalCommanderStore.GrantTestItems (ledger operation
    // explicit-test-allocation, item continuation local-commander-v1); "awaken-ready" then drives one owned
    // hero through the regular store operations (experience books, star promotion with star tokens of its
    // rarity, skill upgrades with its own sculptures) to star 4 with exactly one skill level missing, so
    // the client can test the last skill upgrade, awakening and the promotion to star 5.
    // "skills-max" (local-combat-skills-v1 A/B client test): the same, but a hero that is not owned is first composed from its own
    // marked sculptures and EVERY skill (active slot 1 and passives 2..4) ends at its maximum level; nothing is awakened.
    internal static List<object> PrepareCommander(NpgsqlDataSource data,LocalCommanderStore store,long account,long character,string mode,int heroId,
        string keyPrefix="fixture-commander")
    {
        var rules=store.Rules;var ops=new List<object>();var n=0;
        string Key(string what)=>$"{keyPrefix}-{what}-{++n}";
        JsonObject Hero()
        {
            using var db=data.OpenConnection();
            using var c=new NpgsqlCommand("""
                SELECT coalesce((SELECT message::text FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2),
                                (SELECT message::text FROM native_hero_state WHERE character_id=$1 AND hero_id=$2))
                """,db);
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(heroId);
            return c.ExecuteScalar() is string json?JsonNode.Parse(json)!.AsObject():throw new InvalidDataException("Fixture commander hero not owned: "+heroId);
        }
        if(mode=="skills-max")
        {
            using var db=data.OpenConnection();
            using var c=new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM local_commander_heroes WHERE character_id=$1 AND hero_id=$2)
                    OR EXISTS(SELECT 1 FROM native_hero_state WHERE character_id=$1 AND hero_id=$2)
                """,db);
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(heroId);
            if(c.ExecuteScalar() is not true)
            {
                var piece=rules.Pieces.Values.Where(p=>p.HeroId==heroId && p.FusionNum>0).OrderBy(p=>p.Id).FirstOrDefault()
                    ??throw new InvalidDataException("Fixture commander without sculptures: "+heroId);
                var pieces=store.GrantTestItems(account,character,Key("pieces"),new Dictionary<int,long>{[piece.Id]=piece.FusionNum});
                var composed=store.Compose(account,character,Key("compose"),piece.Id);
                ops.Add(new{operation=composed.Operation,key=composed.OperationKey,piece=piece.Id,count=piece.FusionNum,itemEventId=pieces.ItemEventId});
            }
        }
        _=Hero();
        var rarity=rules.Rarity(heroId);var own=rules.Hero(heroId,1).PieceId;
        // Star tokens of the hero's rarity (hero_Piece without hero, MaterialExp>0); rarity 1 has none in items_items.
        var tokens=rules.Pieces.Values.Where(p=>p.HeroId==0 && p.MaterialExp>0 && p.Rare==rarity).OrderByDescending(p=>p.MaterialExp).ToArray();
        var universal=rules.Pieces.Values.Where(p=>p.HeroId==0 && p.FusionNum==0 && p.MaterialExp==0 && p.Rare==rarity).Select(p=>p.Id).ToArray();
        if(rarity<2 || tokens.Length==0 || own<=0)throw new InvalidDataException("Fixture commander needs a hero with original star tokens and sculptures");
        var grant=new Dictionary<int,long>{[47]=20,[48]=20,[128]=50,[130]=50,[150]=120,[131]=3,[own]=600};
        foreach(var token in tokens)grant[token.Id]=token.MaterialExp>=800?60:20;
        foreach(var id in universal)grant[id]=100;
        var granted=store.GrantTestItems(account,character,Key("items"),grant);
        ops.Add(new{operation="explicit-test-allocation",items=grant.OrderBy(g=>g.Key).Select(g=>new{id=g.Key,count=g.Value}),granted.ItemEventId});
        // local-commanders-v2 client test: tavern keys, legend marks/chest, reset items, universal sculptures (LocalLegendTavern).
        if(mode=="tavern-v2"){ops.AddRange(LocalLegendTavern.PrepareFixture(store,account,character,keyPrefix));return ops;}
        if(mode is not ("awaken-ready" or "skills-max"))return ops;

        if(rules.Awake(heroId) is null)throw new InvalidDataException("Hero has no original hero_Awake row: "+heroId);
        int hall;
        using(var db=data.OpenConnection())
        using(var c=new NpgsqlCommand("SELECT level FROM buildings WHERE character_id=$1 AND kind='city_hall' ORDER BY id LIMIT 1",db))
        {c.Parameters.AddWithValue(character);hall=(int)c.ExecuteScalar()!;}
        var best=tokens[0];
        for(var guard=0;;guard++)
        {
            if(guard>1000)throw new InvalidDataException("Commander preparation did not converge");
            var h=Hero();var star=LocalCommanderRules.Int(h,"Star");var level=LocalCommanderRules.Int(h,"Level");
            var cap=rules.LevelCap(star,hall);
            if(level<cap)
            {
                // Just enough 50 000-EP books (item 150) for the current cap; the rest stays for the client test.
                var needed=-LocalCommanderRules.Long(h,"Exp");
                for(var l=level+1;l<=cap;l++)needed+=rules.NeedExperience(heroId,l);
                var books=(int)Math.Max(1,(needed+49_999)/50_000);
                var xp=store.AddExperience(account,character,Key("xp"),new Rok.Progression.NativeHeroXpRequest(heroId,150,books));
                ops.Add(new{operation=xp.Operation,key=xp.OperationKey,item=150,count=books,levelAfter=xp.Ack["LevelAfter"]?.GetValue<int>()});
                continue;
            }
            if(star>=4)break;
            if(cap<rules.LevelCap(star,25))
                throw new InvalidDataException($"awaken-ready needs commander level {rules.LevelCap(star,25)}, City Hall {hall} caps at {cap}: use -FixtureHall 11 or higher");
            var missing=rules.Hero(heroId,star).NeedExp-LocalCommanderRules.Long(h,"StarExp");
            var count=(int)((missing+best.MaterialExp-1)/best.MaterialExp);
            var promoted=store.UpgradeStar(account,character,Key("star"),heroId,Enumerable.Repeat(best.Id,count).ToArray());
            ops.Add(new{operation=promoted.Operation,key=promoted.OperationKey,item=best.Id,count,starAfter=promoted.Ack["StarAfter"]?.GetValue<int>()});
        }
        for(var guard=0;;guard++)
        {
            if(guard>100)throw new InvalidDataException("Skill preparation did not converge");
            var skills=Hero()["Skills"]!.AsArray().Select(s=>s!.AsObject()).ToArray();
            var open=skills.Sum(s=>rules.SkillMaxLevel(LocalCommanderRules.Int(s,"SkillId"))-LocalCommanderRules.Int(s,"Level"));
            if(skills.Length<4)throw new InvalidDataException("Star 4 hero without four skills");
            if(open<=(mode=="skills-max"?0:1))break;
            var skill=store.UpgradeSkill(account,character,Key("skill"),heroId,own);
            ops.Add(new{operation=skill.Operation,key=skill.OperationKey,item=own,slot=skill.Ack["SkillId"]?.GetValue<int>(),levelAfter=skill.Ack["Level"]?.GetValue<int>(),cost=skill.Ack["Cost"]?.GetValue<long>()});
        }
        return ops;
    }

    // Self test of a DISPOSABLE copy of a fixture clone on the started host (hosted services and
    // HTTPS listeners run; no gateway socket, no client): gateway login of every SDK profile,
    // login acknowledgement, building list, power projection and troop stock per character.
    public static bool Verify(string output,IServiceProvider services,NativeQuestProfilesV520 profiles,LocalSdkCredentialIssuer issuer,
        NativeDispatcherDirectory directory,NativePowerStore power,TrainingStore training)
    {
        if(File.Exists(output))throw new IOException("Preserve existing verification evidence: "+output);
        var results=new List<object>();var failed=0;
        void Check(string name,bool ok,object? detail=null){results.Add(new{name,ok,detail});if(!ok)failed++;}
        var protocol=services.GetRequiredService<VersionedProtocolAdapter>();
        var characters=new List<object>();
        // Preset equipment: character whose smithy/equipment client path is exercised on this copy.
        var equipmentCharacter=(long)Env("ROK_MULTIPLAYER_FIXTURE_VERIFY_EQUIPMENT",0);
        // -FixtureGuides of the fixture receipt: the stored guide state is served through the gateway (8035).
        var guideMode=(Environment.GetEnvironmentVariable("ROK_MULTIPLAYER_FIXTURE_VERIFY_GUIDES")??"").Trim();
        object? equipment=null;
        foreach(var port in profiles.Ports.Order())
        {
            try
            {
                var credential=profiles.Credential(port);
                var request=protocol.Frame("ApiLoginReq",new Dictionary<string,object?>
                {
                    ["Acc"]=new Dictionary<string,object?>{["AppUid"]=credential.AppUid,["AppId"]=LocalSdkCredentialIssuer.AppId,["AppToken"]=credential.Token},
                    ["Udid"]="multiplayer-fixture-check",["GameVersion"]=protocol.Version
                });
                var login=protocol.TryDecodeClientFrame(request,out var frame,out _)?frame!:throw new InvalidDataException("Client frame");
                var session=new NativeGatewaySession(issuer,directory.Resolve);
                Check($"port-{port}-gateway-login",session.Accept(login,protocol.Version) && session.Actor is PostgresNativeGameStore);
                var actor=(PostgresNativeGameStore)session.Actor!;
                var account=long.Parse(actor.AppUid,CultureInfo.InvariantCulture);var character=actor.PlayerId-1_000_000;
                // local-guard-tower-v1: the game socket provisions a missing Watchtower before the login bootstrap.
                var towerCreated=LocalGuardTower.Current?.Ensure(account,character);
                var reply=directory.Create(credential,actor).Reply(login)??throw new InvalidDataException("No login reply");
                var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
                while(offset<reply.Length && protocol.TryDecodeFrame(reply.AsSpan(offset),out var f,out var consumed)){frames.Add(f!);offset+=consumed;}
                var ack=frames.FirstOrDefault(f=>f.ApiName=="ApiLoginAck");
                var hall=ack?.Fields?.GetValueOrDefault("TownCenterLevel") is { } level?Convert.ToInt32(level,CultureInfo.InvariantCulture):-1;
                Check($"port-{port}-login-ack",ack is not null && offset==reply.Length,string.Join(",",frames.Select(f=>f.ApiName)));
                var list=actor.BuildingSnapshot(character.ToString(CultureInfo.InvariantCulture));
                var listedHall=list.Where(b=>Convert.ToInt32(b["Type"],CultureInfo.InvariantCulture)==1).Select(b=>Convert.ToInt32(b["Level"],CultureInfo.InvariantCulture)).DefaultIfEmpty(-1).Max();
                Check($"port-{port}-hall-consistent",hall>0 && hall==listedHall,new{loginAck=hall,buildingList=listedHall});
                Check($"port-{port}-no-running-building",list.All(b=>Convert.ToInt32(b["State"],CultureInfo.InvariantCulture)==1));
                if(towerCreated is not null)
                    Check($"port-{port}-guard-tower",list.Count(b=>Convert.ToInt32(b["Type"],CultureInfo.InvariantCulture)==LocalGuardTower.Type)==1 &&
                        LocalGuardTower.Current!.Ensure(account,character)==false,new{provisionedAtLogin=towerCreated,rule=LocalGuardTower.Revision});
                // ApiGetBuildingListReq (203) as the gateway sends it: dispatcher reply, then the socket's building
                // projection chain (construction, hospital, city upgrade, resource buildings).
                var buildingWire=new Rok.ResourceBuildingsV347.ResourceBuildingWire(protocol,services.GetRequiredService<Rok.ConstructionV231.ConstructionStore>(),
                    services.GetRequiredService<Rok.HospitalUpgradeV264.HospitalUpgradeStore>(),services.GetRequiredService<CityUpgradeStore>(),
                    services.GetRequiredService<Rok.ResourceBuildingsV346.ResourceBuildingStore>());
                var listRequestBytes=protocol.Frame("ApiGetBuildingListReq",new Dictionary<string,object?>());
                var listRequest=protocol.TryDecodeClientFrame(listRequestBytes,out var listFrame,out _)?listFrame!:
                    protocol.TryDecodeFrame(listRequestBytes,out var plainFrame,out _)?plainFrame!:throw new InvalidDataException("203 request frame");
                var raw=directory.Create(credential,actor).Reply(listRequest)??throw new InvalidDataException("No 203 reply");
                var rawIds=protocol.TryDecodeFrame(raw,out var rawFrame,out _) && rawFrame?.Fields?.GetValueOrDefault("List") is System.Collections.IEnumerable rawList
                    ?string.Join(",",rawList.Cast<object?>().Select(x=>(x as IReadOnlyDictionary<string,object?>)?.GetValueOrDefault("Type"))):"undecodable";
                try
                {
                    var projected=buildingWire.PrepareBootstrap(raw,actor);
                    var listAck=protocol.TryDecodeFrame(projected,out var ackFrame,out _)?ackFrame:null;
                    var entries=listAck?.Fields?.GetValueOrDefault("List") is System.Collections.IEnumerable e?e.Cast<object?>().Count():-1;
                    Check($"port-{port}-building-list-203",listAck?.ApiName=="ApiGetBuildingListAck" && entries==list.Length,new{entries,buildings=list.Length});
                }
                catch(InvalidDataException error){Check($"port-{port}-building-list-203",false,error.Message+" raw types "+rawIds);}
                var snapshot=power.Read(account,character);
                Check($"port-{port}-power-projection",snapshot.Total>0 && snapshot.Peak>=snapshot.Total,snapshot);
                if(guideMode=="alliance")
                {
                    // -FixtureGuides alliance: ApiGetValueReq (8035) as KVHandler.Load sends it for TriggerTutorialState.
                    var kvBytes=protocol.Frame("ApiGetValueReq",new Dictionary<string,object?>{["Id"]=actor.PlayerId,["Key"]=TriggerTutorialStateKey});
                    var kvRequest=protocol.TryDecodeClientFrame(kvBytes,out var kvFrame,out _)?kvFrame!:
                        protocol.TryDecodeFrame(kvBytes,out var kvPlain,out _)?kvPlain!:throw new InvalidDataException("8035 request frame");
                    var kvReply=directory.Create(credential,actor).Reply(kvRequest);
                    var kvAck=kvReply is not null && protocol.TryDecodeFrame(kvReply,out var kvAckFrame,out _)?kvAckFrame:null;
                    var value=kvAck?.Fields?.GetValueOrDefault("Value") as string;
                    var state=value is { Length:>0 }?JsonNode.Parse(value) as JsonObject:null;
                    Check($"port-{port}-alliance-guides-finished",kvAck?.ApiName=="ApiGetValueAck" && state is not null &&
                        AllianceGuideKeys.All(k=>state[k] is JsonValue v && v.TryGetValue<bool>(out var done) && done),new{api=kvAck?.ApiName,value});
                }
                var troops=training.Snapshot(account,character);
                characters.Add(new{port,account,character,townCenterLevel=hall,power=snapshot,infantryStock=troops.Stock,
                    buildings=list.Select(b=>new{id=b["Id"],type=b["Type"],level=b["Level"],state=b["State"]})});
                if(equipmentCharacter==character)equipment=VerifyEquipment(Check,protocol,actor,account,character,list,power);
            }
            catch(Exception error) when(error is InvalidDataException or InvalidOperationException or UnauthorizedAccessException or NpgsqlException)
            {Check($"port-{port}-exception",false,error.GetType().Name+": "+error.Message);}
        }
        if(equipmentCharacter>0)Check("equipment-character-verified",equipment is not null,equipmentCharacter);
        using(var file=new FileStream(output,FileMode.CreateNew))
            JsonSerializer.Serialize(file,new{passed=failed==0,failed,checks=results,characters,equipment,nativeClientAccepted=false},new JsonSerializerOptions{WriteIndented=true});
        Console.WriteLine($"MULTIPLAYER_FIXTURE_VERIFY passed={failed==0} failed={failed} checks={results.Count}");
        return failed==0;
    }

    // Preset equipment on the disposable copy: smithy and test allocation as the client sees them, then the
    // click-plan path through the original messages (list, order status, forge, equip, material production).
    private static object VerifyEquipment(Action<string,bool,object?> check,VersionedProtocolAdapter protocol,PostgresNativeGameStore actor,
        long account,long character,Dictionary<string,object?>[] list,NativePowerStore power)
    {
        var store=LocalEquipmentService.Current??throw new InvalidDataException("Preset equipment requires local-equipment-v1 on the verification host");
        var wire=new LocalEquipmentWire(protocol,store);
        VersionedProtocolAdapter.GatewayFrame Request(string api,Dictionary<string,object?> fields)
        {
            var bytes=protocol.Frame(api,fields);
            return protocol.TryDecodeFrame(bytes,out var f,out var used) && used==bytes.Length && f is not null?f:throw new InvalidDataException("Request roundtrip failed: "+api);
        }
        List<VersionedProtocolAdapter.GatewayFrame> Decode(byte[] bytes)
        {
            var frames=new List<VersionedProtocolAdapter.GatewayFrame>();var offset=0;
            while(offset<bytes.Length)
            {
                if(!protocol.TryDecodeFrame(bytes.AsSpan(offset),out var f,out var used) || f is null || used<=0)throw new InvalidDataException("Reply decode failed");
                frames.Add(f);offset+=used;
            }
            return frames;
        }
        static string Names(IEnumerable<VersionedProtocolAdapter.GatewayFrame> frames)=>string.Join(",",frames.Select(f=>f.ApiName));
        static int I(object? value)=>Convert.ToInt32(value,CultureInfo.InvariantCulture);

        var smithies=list.Where(b=>I(b["Type"])==store.Rules.Settings.SmithyBuildingType).ToArray();
        check("equipment-smithy-built",smithies.Length==1 && I(smithies[0]["Level"])>=1 && I(smithies[0]["State"])==1,
            smithies.Select(b=>new{id=b["Id"],level=b["Level"],state=b["State"]}));
        var smithy=smithies.Length==1?(string)smithies[0]["Id"]!:throw new InvalidDataException("Exactly one smithy required");
        var bootstrap=actor.ProgressionBootstrap();
        var stock=bootstrap.Inventory.Items.GroupBy(i=>i.Id).ToDictionary(g=>g.Key,g=>g.Sum(i=>i.Count));
        var missing=LocalEquipmentComponentChecks.FixtureItems.Where(g=>stock.GetValueOrDefault(g.Key)<g.Value).Select(g=>g.Key).ToArray();
        check("equipment-test-items-in-item-bootstrap",missing.Length==0,new{missing});
        var gold=((IEnumerable<object>)actor.BuildingResources(character.ToString(CultureInfo.InvariantCulture))["Res"]!).Cast<Dictionary<string,object?>>()
            .Where(r=>I(r["Type"])==4).Select(r=>Convert.ToInt64(r["Value"],CultureInfo.InvariantCulture)).Single();
        check("equipment-test-gold",gold>=LocalEquipmentComponentChecks.FixtureGold,gold);

        var listFrames=Decode(wire.Read(Request("ApiGetEquipmentsListReq",new()),actor));
        var listedIds=LocalEquipmentComponentChecks.WireEquipIds(listFrames);
        check("equipment-list-client-cfg-lookup",listedIds.All(id=>LocalEquipmentComponentChecks.ClientCfg(store.Rules,id) is not null),listedIds);
        check("equipment-list-replies",Names(listFrames)=="ApiEquipComposeProbsNtf,ApiEquipBluePrintDisplayNtf,ApiGetEquipmentsListAck",Names(listFrames));
        var status=Decode(wire.Read(Request("ApiGetEquipMaterialOrdersStatusReq",new(){["BuildingId"]=smithy}),actor));
        check("equipment-order-status-ntf-and-commack",Names(status)=="ApiEquipMaterialOrderStatusNtf,ApiCommAck" &&
            I(status[1].Fields!["Api"])==9750 && I(status[1].Fields!["Code"])==1 &&
            status[0].Fields!["OrdersStatus"] is IEnumerable<object?> slots && slots.Count()==store.Rules.Settings.OrderSlots,Names(status));

        // Forge the common weapon 20112 (original Coin 100000, blueprint 21112, 100x412).
        var composeRequest=Request("ApiComposeEquipmentReq",new(){["BuildingId"]=smithy,["EquipmentCfgId"]=20112});
        var composed=wire.Execute(composeRequest,actor,"fixture-verify-compose");
        check("equipment-compose-20112",composed.Result is not null,composed.Denial is null?null:Names(Decode(composed.Denial)));
        if(composed.Result is not {} forged)return new{smithy,gold,forged=false};
        var equipId=forged.Ack["EquipId"]!.GetValue<string>();
        var forgedFrames=Decode(wire.Success(composeRequest,forged));
        check("equipment-compose-replies",Names(forgedFrames)=="ApiEquipmentGetNtf,ApiComposeEquipmentAck" &&
            forged.Gold==gold-store.Rules.Row(20112).Cost.Coin,new{equipId,goldAfter=forged.Gold});
        // Client SetUIResult: cfgData = GetEquipmentCfg(tonumber(Split(Id,"_")[1])) must exist.
        var wireIds=LocalEquipmentComponentChecks.WireEquipIds(forgedFrames);
        check("equipment-compose-client-cfg-lookup",wireIds.Count==2 && wireIds.All(id=>LocalEquipmentComponentChecks.ClientCfg(store.Rules,id)==20112),wireIds);

        // Equip it on the highest-level commander (overlay first, then the hero bootstrap).
        var levels=bootstrap.Heroes.ToDictionary(h=>h.Document.HeroId,h=>h.Document.Level);
        foreach(var hero in LocalCommanderService.Current?.OverlayHeroes(account,character)??[])
            levels[LocalCommanderRules.Id(hero)]=LocalCommanderRules.Int(hero,"Level");
        var (heroId,heroLevel)=levels.OrderByDescending(h=>h.Value).ThenBy(h=>h.Key).Select(h=>(h.Key,h.Value)).FirstOrDefault();
        check("equipment-commander-level",heroLevel>=store.Rules.Row(20112).HeroLevel,new{heroId,heroLevel,required=store.Rules.Row(20112).HeroLevel});
        var before=power.Read(account,character);
        var equipRequest=Request("ApiEquipHeroReq",new(){["EquipId"]=equipId,["HeroId"]=heroId,["Slot"]=1,["PageIdx"]=0});
        var equipped=wire.Execute(equipRequest,actor,"fixture-verify-equip");
        check("equipment-equip-commander",equipped.Result is not null,equipped.Denial is null?null:Names(Decode(equipped.Denial)));
        var after=power.Read(account,character);
        if(equipped.Result is {} worn)
        {
            var frames=Decode(wire.Success(equipRequest,worn));
            check("equipment-equip-replies",Names(frames)=="ApiHeroUpdateNtf,ApiEquipmentGetNtf,ApiCommAck" &&
                frames[0].Fields!["Equipments"] is IEnumerable<object?> heroEquipments && heroEquipments.Count()==1,Names(frames));
            check("equipment-commander-power",after.HeroPower-before.HeroPower==store.Rules.Power(20112,0,0) && after.Peak>=after.Total,
                new{before=before.HeroPower,after=after.HeroPower,expected=store.Rules.Power(20112,0,0)});
        }

        // Material production queue (slot 1, iron ore 412, original ProduceTime 720 s) and material compose 4x411 -> 418
        // (ComposeEquipMaterialReq.Count = input items, as the original client sends it).
        var orderRequest=Request("ApiEquipMaterialOrderAddReq",new(){["BuildingId"]=smithy,
            ["Order"]=new Dictionary<string,object?>{["Index"]=1,["ItemId"]=412,["Count"]=1,["Seckill"]=false}});
        var ordered=wire.Execute(orderRequest,actor,"fixture-verify-order");
        var producing=ordered.Result?.Orders?.FirstOrDefault(o=>I(o["Index"])==1);
        check("equipment-material-order",producing is not null && I(producing["State"])==LocalEquipmentStore.Producing &&
            Convert.ToInt64(producing["TotalTime"],CultureInfo.InvariantCulture)==store.Rules.ProduceSeconds[412]*1000L,
            ordered.Denial is null?producing:Names(Decode(ordered.Denial)));
        var materialRequest=Request("ApiComposeEquipMaterialReq",new(){["BuildingId"]=smithy,["ItemId"]=411,["Count"]=4});
        var material=wire.Execute(materialRequest,actor,"fixture-verify-material");
        check("equipment-material-compose",material.Result?.Ack["ItemId"]?.GetValue<int>()==418,material.Denial is null?null:Names(Decode(material.Denial)));
        // Blueprint tab: 30 fragments 22001 -> blueprint 21001, request as the client sends it (ItemId = fragment, Count = 30).
        var blueprintRequest=Request("ApiComposeEquipMaterialReq",new(){["BuildingId"]=smithy,["ItemId"]=22001,["Count"]=30});
        var blueprint=wire.Execute(blueprintRequest,actor,"fixture-verify-blueprint");
        check("equipment-blueprint-compose",blueprint.Result?.Ack["ItemId"]?.GetValue<int>()==21001 &&
            Names(Decode(wire.Success(blueprintRequest,blueprint.Result!)))=="ApiComposeEquipMaterialAck",blueprint.Denial is null?null:new{reply=Names(Decode(blueprint.Denial)),blueprint.Reason});
        return new{smithy,gold,equipId,heroId,heroLevel,heroPowerBefore=before.HeroPower,heroPowerAfter=after.HeroPower,
            stock=LocalEquipmentComponentChecks.FixtureItems.ToDictionary(g=>g.Key.ToString(CultureInfo.InvariantCulture),g=>stock.GetValueOrDefault(g.Key))};
    }
}
