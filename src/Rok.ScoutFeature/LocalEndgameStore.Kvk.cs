using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rule local-kvk-v1 (docs/local-rules/endgame.md): a minimal Lost Kingdom season on one shared
// realm (the LostLand server id). Original contracts: LostLandHandler (3303/3304, 910 LostLand/Home,
// IsOpen = State LLRunning and ServerTime < CloseTime in ms), stronghold_Stronghold rows of the
// LostLand schema for holy sites and passes. Schedule, membership and positions are own rules.
public sealed partial class LocalEndgameStore
{
    public const string KvkRevision="local-kvk-v1";
    public const long StrongholdHp=100_000; // own display value (no original HP for unoccupied holy sites/passes)
    private Dictionary<int,Dictionary<string,JsonElement>> _strongholds=new();
    public sealed record KvkSeason(int Id,int State,long PreviewMs,long OpenMs,long CloseMs,long EndMs,int Season,int Mode,int Schema,string MapName)
    {
        public bool Running=>State==3;
    }

    private WorldPlacementRules? _kvkPlacement;
    public WorldPlacementRules KvkPlacement=>_kvkPlacement??=Settings.Kvk.LandPointsFile is { Length:>0 } file
        ?Placement with{LandPoints=WorldPlacementRules.LoadLandPoints(file),Terrain=null}:Placement with{LandPoints=null,Terrain=null};
    // local-kvk-season-v1 gates: random Lost Kingdom entry spots only outside every zone ring (evaluated at use time: the
    // season core may be set after construction; the explicit testEntryNear option keeps every land point).
    private WorldPlacementRules KvkEntryPlacement
    {
        get
        {
            var rules=KvkPlacement;
            if(!SeasonOn || !SeasonCore!.Gates || SeasonCore.Zones.Length==0 || rules.LandPoints is not { Count:>0 } points)return rules;
            var outside=points.Where(p=>ZoneOf(p.X,p.Y)==0).ToArray();
            return outside.Length>0?rules with{LandPoints=outside}:rules;
        }
    }
    // local-world-terrain-v2: the home-map terrain mask does not apply to the Lost Kingdom map (other client map).
    private void InitializeKvk(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        var k=Settings.Kvk;
        if(!k.Enabled)return;
        _=KvkPlacement; // fail fast on a broken land point file
        _strongholds=table("stronghold_Stronghold").Where(r=>r["Schema"].GetInt32()==k.Schema).ToDictionary(r=>r["ID"].GetInt32());
        foreach(var s in k.Strongholds)
            if(!_strongholds.ContainsKey(s.Type))throw new InvalidDataException($"endgame.kvk.strongholds: stronghold_Stronghold has no ID {s.Type} in schema {k.Schema}");
    }
    private void InitializeKvkSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_endgame_meta(key text PRIMARY KEY,value bigint NOT NULL)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_kvk_moves(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
             direction text NOT NULL CHECK(direction IN ('enter','home','season-end')),from_realm integer NOT NULL,to_realm integer NOT NULL,
             from_x double precision NOT NULL,from_y double precision NOT NULL,to_x double precision NOT NULL,to_y double precision NOT NULL,
             created_ms bigint NOT NULL,rule_revision text NOT NULL)
            """);
        Exec(db,tx,"ALTER TABLE local_kvk_moves ADD COLUMN IF NOT EXISTS operation_key text");
        Exec(db,tx,"ALTER TABLE local_kvk_moves ADD COLUMN IF NOT EXISTS item_id integer");
        if(Settings.Kvk.Enabled)
        {
            // Anchor: configured epoch seconds, else the first start with the feature (rounded to the UTC day).
            var anchor=Settings.Kvk.AnchorUnixSeconds>0?Settings.Kvk.AnchorUnixSeconds*1000:NowMs/86_400_000*86_400_000;
            // An explicitly configured anchor wins over a stored one (local-kvk-season-v1: settlement tests on a used clone).
            Exec(db,tx,Settings.Kvk.AnchorUnixSeconds>0
                ?"INSERT INTO local_endgame_meta(key,value) VALUES('kvk-anchor-ms',$1) ON CONFLICT(key) DO UPDATE SET value=EXCLUDED.value"
                :"INSERT INTO local_endgame_meta(key,value) VALUES('kvk-anchor-ms',$1) ON CONFLICT(key) DO NOTHING",anchor);
            if(SeasonOn)InitializeSeasonSchema(db,tx);   // local-kvk-season-v1
            if(TitlesOn)InitializeTitleSchema(db,tx);    // local-kingdom-titles-v1
            EnsureStrongholds(db,tx);
        }
    }

    // ---- season --------------------------------------------------------------------------------
    // anchor: Preview at anchor, open after prepareHours, close after openHours, repeat every repeatHours (0 = once).
    // always: running since the anchor, closing 30 days ahead (moving window).
    public KvkSeason? Season(long? nowMs=null)
    {
        var k=Settings.Kvk;
        if(!k.Enabled)return null;
        var now=nowMs??NowMs;
        long anchor;
        using(var db=_data.OpenConnection())anchor=Scalar(db,null,"SELECT value FROM local_endgame_meta WHERE key='kvk-anchor-ms'") as long? ?? now;
        if(k.Schedule=="always")
        {
            var close=now+30L*86_400_000;
            return new(k.LostKingdomId,3,anchor,anchor,close,close,k.Season,k.Mode,k.Schema,k.MapName);
        }
        // local-kvk-season-v1: season.testOpenMinutes (explicit test aid) replaces openHours.
        var prepare=k.PrepareHours*3_600_000L;var open=SeasonLengthMs;var cycle=k.RepeatHours*3_600_000L;
        var start=anchor;var n=1;
        if(cycle>0 && now>anchor){var i=(now-anchor)/cycle;start=anchor+i*cycle;n=(int)i+1;}
        var openAt=start+prepare;var closeAt=openAt+open;
        var state=now<openAt?1:now<closeAt?3:4; // LLClosed (preview), LLRunning, LLClosing (ended)
        return new(k.LostKingdomId,state,start,openAt,closeAt,closeAt,k.Season+n-1,k.Mode,k.Schema,k.MapName);
    }
    public bool Participant(int home)=>Settings.Kvk.Participants.Contains(home);
    // Country of a participating home kingdom = 1-based position in kvk.participants (LLMember.CountryId, 3300 Countries.Id).
    public int CountryOf(long character){using var db=_data.OpenConnection();return Array.IndexOf(Settings.Kvk.Participants,WorldRealms.Home(db,null,character))+1;}
    public int KvkStatusOf(int server)=>0; // ImmigrateLimitServerAck.ServerKvkStatus: own rule, stage K1 for every local kingdom

    // MyLostLandId for the login: the season's LostLand id for every participant of a not finished season.
    public int MyLostLandId(long character)
    {
        if(Season() is not { } s || s.State==4)return 0;
        using var db=_data.OpenConnection();
        return Participant(WorldRealms.Home(db,null,character))?s.Id:0;
    }
    public bool InKvk(long character){using var db=_data.OpenConnection();return WorldRealms.KvkRealm(db,null,character) is not null;}

    // ---- enter / return ------------------------------------------------------------------------
    // Codes: .ErrorCode (KVK4NotOpen 9308 for a closed season, GsKRelocate*).
    public int EnterKvk(long account,long character,int server)
    {
        var k=Settings.Kvk;
        if(!k.Enabled || Season() is not { } s)return 8;
        if(server!=s.Id)return 335;                      // GsKRelocateServerErr
        if(!s.Running)return 9308;                       // KVK4NotOpen
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        if(WorldRealms.KvkRealm(db,tx,character) is not null)return 336;                       // GsKRelocating (already inside)
        if(!Participant(WorldRealms.Home(db,tx,character)))return 342;                          // GsKRelocateConditionNoMatch
        if(Hall(db,tx,character)<k.MinCityHall)return 342;
        if(LocalEndgameRealms.TroopsOutside(db,tx,character))return 378;                      // GsKRelocateCantHaveTroop
        if(LocalEndgameRealms.ScoutsOutside(db,tx,character))return 294;                      // GsMapRelocateHaveScout
        Move(db,tx,character,s.Id,"enter");
        tx.Commit();return 1;
    }
    // KVKMainPage btnHome: the client confirms with item 45 (ITM_TELEPORT_2, "x1 used"); the server consumes one through the
    // inventory continuation (kind local-kvk-home-item-v1, receipt in local_kvk_moves). Without the item: free (own rule).
    public const int HomeTeleportItem=45;
    public int ReturnHome(long account,long character)=>ReturnHome(account,character,Guid.NewGuid().ToString("N")).Code;
    public (int Code,long ItemEventId) ReturnHome(long account,long character,string key)
    {
        int Denial(NpgsqlConnection db,NpgsqlTransaction tx)
        {
            Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
            if(WorldRealms.KvkRealm(db,tx,character) is null)return 377;                        // GsImmigrateSameServer (already home)
            if(LocalEndgameRealms.TroopsOutside(db,tx,character))return 378;
            if(LocalEndgameRealms.ScoutsOutside(db,tx,character))return 294;
            return 1;
        }
        if(_cities is not null && _cities.EndgameItemsEnabled)
        {
            var r=_cities.KvkHomeWithItem(account,character,HomeTeleportItem,key,(db,tx,now)=>Denial(db,tx),
                (db,tx,now,item)=>Move(db,tx,character,null,"home",key,item,now));
            if(r.Code!=-1)return(r.Code,r.ItemEventId);
        }
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var code=Denial(db,tx);if(code!=1)return(code,0);
        Move(db,tx,character,null,"home",key,null);
        tx.Commit();return(1,0);
    }
    // Lazy season end (returnAtEnd): run before the login replies are built.
    public bool ReconcileKvk(long character)
    {
        if(!Settings.Kvk.Enabled || !Settings.Kvk.ReturnAtEnd || Season() is not { } s || s.State!=4)return false;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        if(WorldRealms.KvkRealm(db,tx,character) is null || LocalEndgameRealms.TroopsOutside(db,tx,character))return false;
        Move(db,tx,character,null,"season-end");
        tx.Commit();return true;
    }
    // Explicit test option kvk.testEntryNear {x,y,maxDistance} (only --variant kvk): entering the Lost Kingdom puts the city on
    // the free spot (land point when known, else a ring grid) closest to the given point, at least 90 units away from it.
    private (double X,double Y)? TestEntrySpot(NpgsqlConnection db,NpgsqlTransaction tx,long character,WorldPlacementRules rules)
    {
        if(Settings.Kvk.TestEntryNear is not { } t || WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is null)return null;
        WorldCastlePlacement.Lock(db,tx);
        IEnumerable<(double X,double Y)> candidates=rules.LandPoints is { Count:>0 } land?land:
            Enumerable.Range(1,(int)(t.MaxDistance/30)).SelectMany(r=>Enumerable.Range(0,24).Select(a=>(t.X+r*30*Math.Cos(a*Math.PI/12),t.Y+r*30*Math.Sin(a*Math.PI/12))));
        foreach(var c in candidates.Select(p=>(p,d:WorldCastlePlacement.Distance(p.X,p.Y,t.X,t.Y))).Where(x=>x.d>=90 && x.d<=t.MaxDistance).OrderBy(x=>x.d).Select(x=>x.p))
            if(WorldCastlePlacement.Check(db,tx,rules,c.X,c.Y,WorldCharIds.Castle(character))==WorldPlacementCheck.Free)return c;
        return null;
    }
    private long Move(NpgsqlConnection db,NpgsqlTransaction tx,long character,int? kvk,string direction,string? key=null,int? item=null,long? at=null)
    {
        var from=WorldRealms.Of(db,tx,character);
        var old=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character));
        WorldRealms.SetKvk(db,tx,character,kvk,KvkRevision);
        var to=WorldRealms.Of(db,tx,character);
        // local-world-terrain-v1: the other map's coordinates may be mountains -> random spot near land points of the
        // target map when known (Lost Kingdom: kvk.landPointsFile, home: worldMap.placement.landPointsFile), else ring search.
        var rules=kvk is not null?KvkPlacement:Placement;
        var moved=kvk is not null && TestEntrySpot(db,tx,character,rules) is { } near
            ?WorldObjectRegistry.MoveToRealm(db,tx,WorldCharIds.Castle(character),to,near.X,near.Y)
            :LocalEndgameRealms.MoveCastle(db,tx,character,to,kvk is not null?KvkEntryPlacement:rules,rules.LandPoints is not null?Random.Shared:null);
        var now=at??NowMs; // item path: the inventory clock (receipt time = continuation CommittedMs)
        Exec(db,tx,"INSERT INTO local_kvk_moves(character_id,direction,from_realm,to_realm,from_x,from_y,to_x,to_y,created_ms,rule_revision,operation_key,item_id) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12)",
            character,direction,from,to,old?.X??moved.X,old?.Y??moved.Y,moved.X,moved.Y,now,KvkRevision,(object?)key??DBNull.Value,(object?)item??DBNull.Value);
        return now;
    }

    // ---- holy sites and passes ----------------------------------------------------------------
    // Map objects of the LostLand realm (kind npc, payload wire Fortresses/Passes); created once.
    private void EnsureStrongholds(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        var k=Settings.Kvk;
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_kvk_strongholds(slot integer PRIMARY KEY,char_id bigint NOT NULL UNIQUE,stronghold_id integer NOT NULL,realm integer NOT NULL)");
        InitializeCombatSchema(db,tx); // local-kvk-combat-v1 ownership/honour columns
        for(var slot=0;slot<k.Strongholds.Length;slot++)
        {
            var s=k.Strongholds[slot];
            var row=_strongholds[s.Type];
            var pass=row["Type"].GetInt32()==10; // stronghold_Stronghold Type 10 = pass
            var fields=StrongholdFields(row,0,s.X,s.Y);
            var payload=JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]=pass?"Passes":"Fortresses",["fields"]=fields});
            if(StrongholdStates(db,tx,"slot=$1",slot).SingleOrDefault() is { } existing)
            {
                // Older payloads (without Captain.SkillSystem / HP) are rewritten in place; owner/protection stay (local-kvk-combat-v1).
                var current=StrongholdPayload(db,tx,existing,false,NowMs);
                if(WorldObjectRegistry.Get(db,tx,existing.CharId) is { } known && known.PayloadJson!=WorldObjectRegistry.CanonicalPayload(current))
                    WorldObjectRegistry.UpdatePayload(db,tx,existing.CharId,current);
                continue;
            }
            var o=WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,s.X,s.Y,row["Radius"].GetInt32(),payload);
            Exec(db,tx,"UPDATE world_objects SET realm=$2 WHERE char_id=$1",o.CharId,k.LostKingdomId);
            Exec(db,tx,"INSERT INTO local_kvk_strongholds(slot,char_id,stronghold_id,realm) VALUES($1,$2,$3,$4)",slot,o.CharId,s.Type,k.LostKingdomId);
        }
        EnsureTemples(db,tx);
    }
    // local-kingdom-titles-v1: one Lost Temple per home kingdom in its own realm (slot 1000 + index, synthetic stronghold id).
    private void EnsureTemples(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(!TitlesOn)return;
        var row=TempleRow;var kingdoms=TempleKingdoms;
        for(var i=0;i<kingdoms.Length;i++)
        {
            var slot=TempleSlotBase+i;
            if(StrongholdStates(db,tx,"slot=$1",slot).SingleOrDefault() is { } existing)
            {
                var current=StrongholdPayload(db,tx,existing,false,NowMs);
                if(WorldObjectRegistry.Get(db,tx,existing.CharId) is { } known && known.PayloadJson!=WorldObjectRegistry.CanonicalPayload(current))
                    WorldObjectRegistry.UpdatePayload(db,tx,existing.CharId,current);
                continue;
            }
            var (x,y)=TempleSpot(Titles!.TempleX,Titles.TempleY);
            var payload=JsonSerializer.Serialize(new Dictionary<string,object?>{["wire"]="Fortresses",["fields"]=StrongholdFields(row,0,x,y)});
            var o=WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,x,y,row["Radius"].GetInt32(),payload);
            Exec(db,tx,"UPDATE world_objects SET realm=$2 WHERE char_id=$1",o.CharId,kingdoms[i]);
            Exec(db,tx,"INSERT INTO local_kvk_strongholds(slot,char_id,stronghold_id,realm) VALUES($1,$2,$3,$4)",slot,o.CharId,TempleStrongholdKey,kingdoms[i]);
        }
    }
    // The configured point, or the nearest spot that the home-map terrain mask leaves free for a fort (spiral, 30 units).
    private (double X,double Y) TempleSpot(double x,double y)
    {
        if(Placement.Terrain is null || Placement.ObjectTerrainClear(x,y,WorldTerrainObject.Fort))return(x,y);
        for(var r=1;r<=40;r++)for(var a=0;a<24;a++)
        {
            var (px,py)=(x+r*30*Math.Cos(a*Math.PI/12),y+r*30*Math.Sin(a*Math.PI/12));
            if(px is >60 and <7140 && py is >60 and <7140 && Placement.ObjectTerrainClear(px,py,WorldTerrainObject.Fort))return(px,py);
        }
        return(x,y);
    }
    // MapPass/MapFortress required fields (WorldMapHandler 278/279): Char, Type, Status, StatusEndTime, Territory, Captain.
    private Dictionary<string,object?> StrongholdFields(Dictionary<string,JsonElement> row,long charId,double x,double y)
    {
        var pass=row["Type"].GetInt32()==10;
        var f=new Dictionary<string,object?>
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=charId,["Type"]=pass?5:4,["Pos"]=new Dictionary<string,object?>{["X"]=(float)x,["Y"]=(float)y},
                ["Radius"]=(float)row["Radius"].GetInt32(),["Dir"]=new Dictionary<string,object?>{["X"]=0f,["Y"]=1f},["AllianceId"]=0L},
            ["Type"]=row["ID"].GetInt32(),["Status"]=2,["StatusEndTime"]=0L, // StrongholdStatusRest, no protection end
            ["Territory"]=new Dictionary<string,object?>{["OccupyTime"]=0L,["Radius"]=row["Radius"].GetInt32()},
            // WorldMapHandler p87 _BuildMapCaptain -> p84 _BuildSkillSystem indexes Captain.SkillSystem without a nil check
            // (client crash WorldMapHandler.lua:2362 in the KvK test of endgame-015): empty SkillSystem like the castle captain.
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=0L,["PlayerName"]="",["TroopId"]=0L,["Heros"]=Array.Empty<object>(),
                ["SkillSystem"]=new Dictionary<string,object?>{["Casting"]=Array.Empty<object>(),["Buffs"]=Array.Empty<object>()}},
            // p105 _BuildPass / p107 _BuildFortress read HP.MaxHP and HP.HP unchecked (MapBuildingHP required fields). Own value: full.
            ["HP"]=new Dictionary<string,object?>{["HP"]=StrongholdHp,["MaxHP"]=StrongholdHp},
            ["IsFighting"]=false,["Buffs"]=Array.Empty<object>()
        };
        if(row["NpcType"].GetInt32() is var npc and >0)f["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=npc};
        if(pass){f["OpenStatus"]=Settings.Kvk.PassesOpen?2:0;f["PassOpenTime"]=0L;}
        return f;
    }
    public IReadOnlyList<WorldObject> Strongholds()
    {
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT to_regclass('local_kvk_strongholds') IS NOT NULL") is not true)return [];
        var ids=new List<long>();
        using(var c=WorldObjectRegistry.Cmd(db,null,"SELECT char_id FROM local_kvk_strongholds ORDER BY slot"))using(var r=c.ExecuteReader())while(r.Read())ids.Add(r.GetInt64(0));
        return WorldObjectRegistry.GetMany(db,null,ids);
    }
}
