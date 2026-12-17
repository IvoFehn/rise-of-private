using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rules local-world-pve-v1 (docs/local-rules/combat.md, section "Weltkarte/PvE-Rest"): additions on top of
// local-combat-v1 / local-pvp-v1, switched by the section "worldPve" of config/local-game-rules.json
// (ROK_LOCAL_GAME_RULES). Without the section (or enabled=false) every rule below is off and
// local-combat-v1 behaves exactly as before (907 refused with 8, one attacker per barbarian).
public sealed record LocalApPurchaseSettings(int FreeAp,int GemAp,int GemCostBase,int GemCostStep,int GemCostMax);
public sealed record LocalEventBarbarianSettings(int[] Rows,int PerCastle,int GlobalCount,double CastleRadius);
public sealed record LocalTestMidpointBarbarian(int Level,double TroopFactor,long CharacterA,long CharacterB);
// TEST AID worldPve.eventBarbarians.testNear: one event barbarian of row Row Distance world units next to each listed character's castle.
public sealed record LocalTestNearEventBarbarian(int Row,double Distance,long[] Characters);
public sealed record LocalWorldPveSettings(string Revision,bool MultiAttack,LocalApPurchaseSettings? ApPurchase,LocalEventBarbarianSettings? EventBarbarians=null,bool ReportStats=false)
{
    // TEST AID only (worldPve.testMidpointBarbarian, never in the shipped config): one barbarian of the given level with
    // troopFactor x its original troops halfway between the castles of two characters (equal march time), respawned when gone.
    public LocalTestMidpointBarbarian? TestMidpoint {get;init;}
    public LocalTestNearEventBarbarian? TestNear {get;init;}
    public static LocalWorldPveSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalWorldPveSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalWorldPveSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("worldPve",out var s) || !s.GetProperty("enabled").GetBoolean())return null;
        var revision=s.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-world-pve-",StringComparison.Ordinal))throw new InvalidDataException("worldPve.revision must start with local-world-pve-");
        static T Get<T>(JsonElement e,string name,T fallback,Func<JsonElement,T> read)=>e.ValueKind==JsonValueKind.Object && e.TryGetProperty(name,out var v)?read(v):fallback;
        LocalApPurchaseSettings? ap=null;
        if(s.TryGetProperty("apPurchase",out var a) && Get(a,"enabled",false,v=>v.GetBoolean()))
        {
            ap=new(Get(a,"freeAp",500,v=>v.GetInt32()),Get(a,"gemAp",500,v=>v.GetInt32()),Get(a,"gemCostBase",100,v=>v.GetInt32()),
                Get(a,"gemCostStep",50,v=>v.GetInt32()),Get(a,"gemCostMax",1000,v=>v.GetInt32()));
            if(ap.FreeAp is <0 or >100000 || ap.GemAp is <1 or >100000 || ap.GemCostBase is <0 or >100000 || ap.GemCostStep is <0 or >100000 || ap.GemCostMax<ap.GemCostBase)
                throw new InvalidDataException("worldPve.apPurchase out of range");
        }
        LocalEventBarbarianSettings? ev=null;
        if(s.TryGetProperty("eventBarbarians",out var eb) && Get(eb,"enabled",false,v=>v.GetBoolean()))
        {
            ev=new(eb.GetProperty("rows").EnumerateArray().Select(x=>x.GetInt32()).Distinct().ToArray(),Get(eb,"perCastle",1,v=>v.GetInt32()),
                Get(eb,"globalCount",20,v=>v.GetInt32()),Get(eb,"castleRadius",600d,v=>v.GetDouble()));
            if(ev.Rows.Length is 0 or >20 || ev.Rows.Any(r=>r<=40) || ev.PerCastle is <0 or >10 || ev.GlobalCount is <0 or >1000 || ev.CastleRadius is <60 or >3600)
                throw new InvalidDataException("worldPve.eventBarbarians out of range");
        }
        LocalTestNearEventBarbarian? near=null;
        if(ev is not null && eb.TryGetProperty("testNear",out var tn) && Get(tn,"enabled",false,v=>v.GetBoolean()))
        {
            near=new(Get(tn,"row",ev.Rows[0],v=>v.GetInt32()),Get(tn,"distance",36d,v=>v.GetDouble()),
                tn.GetProperty("characters").EnumerateArray().Select(x=>x.GetInt64()).Distinct().ToArray());
            if(!ev.Rows.Contains(near.Row) || !double.IsFinite(near.Distance) || near.Distance is <24 or >600 || near.Characters.Length is 0 or >10 || near.Characters.Any(c=>c<=0))
                throw new InvalidDataException("worldPve.eventBarbarians.testNear out of range");
        }
        LocalTestMidpointBarbarian? mid=null;
        if(s.TryGetProperty("testMidpointBarbarian",out var tm) && Get(tm,"enabled",false,v=>v.GetBoolean()))
        {
            var chars=tm.GetProperty("characters").EnumerateArray().Select(x=>x.GetInt64()).ToArray();
            mid=new(Get(tm,"level",1,v=>v.GetInt32()),Get(tm,"troopFactor",1d,v=>v.GetDouble()),chars.Length==2?chars[0]:0,chars.Length==2?chars[1]:0);
            if(chars.Length!=2 || chars[0]<=0 || chars[1]<=0 || chars[0]==chars[1] || mid.Level is <1 or >40 || !double.IsFinite(mid.TroopFactor) || mid.TroopFactor is <=0 or >100)
                throw new InvalidDataException("worldPve.testMidpointBarbarian out of range");
        }
        return new(revision,Get(s,"multiAttack",false,v=>v.GetBoolean()),ap,ev,Get(s,"reportStats",false,v=>v.GetBoolean())){TestMidpoint=mid,TestNear=near};
    }
}

public static class LocalWorldPve
{
    // Registers the configured event barbarian rows (worldPve.eventBarbarians.rows, e.g. Type 12 thieves 301/302) with the
    // combat rules: troops, leader and columns exactly as local-combat-v1 reads ordinary rows (barbarian_Barbarian +
    // pve_troops_*), BType = the row's Type (client MapPopupMgr chooses the popup by NpcInfo.BType).
    public static int ExtendCombat(LocalCombatRules rules,Func<string,Dictionary<string,JsonElement>[]> table)
    {
        if(LocalWorldPveSettings.Current?.EventBarbarians is not { } ev)return 0;
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        static string S(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        var troops=table("pve_troops_Troops").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.ToArray());
        var enemy=table("pve_troops_EnemyTroops").Where(r=>S(r,"ZoneX") is "all" or "").GroupBy(r=>I(r,"EnemyTroops")).ToDictionary(g=>g.Key,g=>g.First());
        var rows=table("barbarian_Barbarian").GroupBy(r=>I(r,"ID")).ToDictionary(g=>g.Key,g=>g.First());
        var added=0;
        foreach(var id in ev.Rows)
        {
            if(!rows.TryGetValue(id,out var r))throw new InvalidDataException("Event barbarian row missing: barbarian_Barbarian "+id);
            if(I(r,"CanRally")==1 && I(r,"OnlyRally")==1)throw new InvalidDataException("Event barbarian "+id+" is rally-only (use the fort pipeline)");
            if(!enemy.TryGetValue(I(r,"EnemyTroops"),out var e) || !troops.TryGetValue(I(e,"Troops"),out var list))throw new InvalidDataException("Event barbarian troops missing "+id);
            var units=new List<LocalEnemyUnit>();
            foreach(var t in list)
            {
                var unit=I(t,"TroopType");
                if(!rules.Units.TryGetValue(unit,out var st))throw new InvalidDataException("Event barbarian unit missing "+unit);
                double Stat(string key,double base_,string buff)=>(D(t,key)>0?D(t,key):base_)*(1+D(t,buff));
                units.Add(new(unit,(long)D(t,"TroopNum"),Stat("ATK",st.Atk,"ATKBuff"),Stat("DEF",st.Def,"DEFBuff"),Stat("HP",st.Hp,"HPBuff")));
            }
            if(units.Count==0 || units.Any(u=>u.Count<=0))throw new InvalidDataException("Event barbarian troops empty "+id);
            if(!rules.HeroRows.TryGetValue(I(e,"Hero1ID"),out var leader))throw new InvalidDataException("Event barbarian commander missing "+I(e,"Hero1ID"));
            rules.AddRow(new(id,Math.Max(1,I(r,"Level")),I(r,"CostAP"),I(r,"KillReward"),(long)D(r,"KillExp"),I(r,"Display"),I(r,"DisappearTick"),(float)D(r,"Radius"),
                I(r,"Recover")==1,leader.HeroId,leader.Star,I(e,"Hero1Level"),I(e,"ReportShowType"),I(e,"StatShowType"),units.ToArray()),I(r,"Type"));
            added++;
        }
        return added;
    }
}

public sealed partial class LocalMarchService
{
    // Own rule worldPve.eventBarbarians: near every castle up to perCastle event barbarians (random configured row, ring
    // MinCastleDistance..castleRadius, origin event:<castle>) and up to globalCount on the whole map (origin event-global).
    private int SpawnEventBarbarians(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        var testAid=EnsureTestMidpointBarbarian(db,tx,now)+EnsureTestNearEventBarbarians(db,tx,now);
        if(LocalWorldPveSettings.Current?.EventBarbarians is not { } ev)return testAid;
        var rows=ev.Rows.Select(id=>C.ByRowId(id)).OfType<LocalBarbarianRow>().ToArray();
        if(rows.Length==0)return testAid;
        var placement=World.Config.Placement;var changes=0;
        foreach(var castle in WorldObjectRegistry.All(db,tx,WorldObjectKind.Castle))
        {
            if(castle.OwnerCharacterId is null)continue;
            var origin="event:"+castle.CharId.ToString(CultureInfo.InvariantCulture);
            var have=(long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin=$1 AND removed_ms IS NULL",origin)!;
            var home=WorldCastlePlacement.OnHomeMap(db,tx,castle);
            for(var i=have;i<ev.PerCastle;i++)
            {
                var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Barbarian,home,()=>
                {
                    var angle=_random.NextDouble()*Math.PI*2;var r=placement.MinCastleDistance+_random.NextDouble()*(ev.CastleRadius-placement.MinCastleDistance);
                    return(Math.Round(castle.X+Math.Cos(angle)*r),Math.Round(castle.Y+Math.Sin(angle)*r));
                });
                if(spot is null)break;
                var spawned=SpawnBarbarianRow(db,tx,origin,spot.Value.X,spot.Value.Y,rows[_random.Next(rows.Length)],now);changes++;
                _logger?.LogInformation("Event barbarian {Id} row {Row} level {Level} at client X:{CX} Y:{CY} (origin {Origin}, castle X:{KX} Y:{KY})",
                    spawned.Id,spawned.RowId,spawned.Level,ClientCoordinate(spawned.X),ClientCoordinate(spawned.Y),origin,ClientCoordinate(castle.X),ClientCoordinate(castle.Y));
            }
        }
        var global=(long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin='event-global' AND removed_ms IS NULL")!;
        var span=WorldGrid.Extent-2*placement.Margin;
        for(var i=global;i<ev.GlobalCount;i++)
        {
            var spot=FreeSpot(db,tx,placement,WorldTerrainObject.Barbarian,true,()=>(Math.Round(placement.Margin+_random.NextDouble()*span),Math.Round(placement.Margin+_random.NextDouble()*span)));
            if(spot is null)break;
            SpawnBarbarianRow(db,tx,"event-global",spot.Value.X,spot.Value.Y,rows[_random.Next(rows.Length)],now);changes++;
        }
        if(!_eventBarbariansLogged)
        {
            // Startup: one line per live event barbarian (ordered by origin), so a client tester can jump to the exact coordinates.
            _eventBarbariansLogged=true;
            var live=Barbarians(db,tx,"removed_ms IS NULL AND state<>'expired'").Where(b=>ev.Rows.Contains(b.RowId)).OrderBy(b=>b.Origin,StringComparer.Ordinal).ThenBy(b=>b.Id).ToArray();
            _logger?.LogInformation("Event barbarians live at startup: {Count}",live.Length);
            foreach(var b in live)
                _logger?.LogInformation("Event barbarian {Id} row {Row} level {Level} at client X:{CX} Y:{CY} (origin {Origin}, state {State})",
                    b.Id,b.RowId,b.Level,ClientCoordinate(b.X),ClientCoordinate(b.Y),b.Origin,b.State);
        }
        return changes+testAid;
    }
    private bool _eventBarbariansLogged;

    // TEST AID worldPve.eventBarbarians.testNear: keeps one live event barbarian (origin test-near:<character>) of row `row`
    // `distance` world units east/west/north/south/diagonal of each listed character's castle (first free point), respawned
    // at the next barbarian refresh when killed or expired. Server log: "Test event barbarian … at client X:… Y:…".
    private int EnsureTestNearEventBarbarians(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        if(LocalWorldPveSettings.Current?.TestNear is not { } t || C.ByRowId(t.Row) is not { } row)return 0;
        var changes=0;
        foreach(var character in t.Characters)
        {
            var origin="test-near:"+character.ToString(CultureInfo.InvariantCulture);
            if((long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin=$1 AND removed_ms IS NULL",origin)!>0)continue;
            if(WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(character)) is not { } castle)continue;
            var d=t.Distance;var q=Math.Round(d/Math.Sqrt(2));
            foreach(var (dx,dy) in new[]{(d,0d),(-d,0d),(0d,d),(0d,-d),(q,q),(-q,q),(q,-q),(-q,-q),(d+12,0d),(-d-12,0d),(0d,d+12),(0d,-d-12)})
            {
                var x=Math.Round(castle.X+dx);var y=Math.Round(castle.Y+dy);
                if(!WorldGrid.Inside(x,y) || WorldObjectRegistry.Query(db,tx,WorldRect.Around(x,y,12)).Any(o=>WorldCastlePlacement.Distance(o.X,o.Y,x,y)<12))continue;
                var spawned=SpawnBarbarianRow(db,tx,origin,x,y,row,now);changes++;
                _logger?.LogInformation("Test event barbarian {Id} row {Row} level {Level} at client X:{CX} Y:{CY} (world {X},{Y}) next to character {Character} castle X:{KX} Y:{KY}",
                    spawned.Id,row.Id,row.Level,ClientCoordinate(x),ClientCoordinate(y),x,y,character,ClientCoordinate(castle.X),ClientCoordinate(castle.Y));
                break;
            }
        }
        return changes;
    }
    private LocalBarbarian SpawnBarbarianRow(NpgsqlConnection db,NpgsqlTransaction tx,string origin,double x,double y,LocalBarbarianRow row,long now)
    {
        var id=WorldCharIds.Sequenced(WorldObjectKind.Npc,(long)Scalar(db,tx,"SELECT nextval('world_object_npc_seq')")!);
        var units=row.Units.GroupBy(u=>u.UnitId).ToDictionary(g=>g.Key,g=>g.Sum(u=>u.Count));
        var b=new LocalBarbarian(id,row.Id,row.Level,x,y,units,units,"alive",null,origin,now,checked(now+C.LifetimeMs(row)));
        Exec(db,tx,"INSERT INTO local_barbarians(id,row_id,level,x,y,units,max_units,state,origin,created_ms,expires_ms,updated_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6::jsonb,$6::jsonb,'alive',$7,$8,$9,$8,$10)",
            id,row.Id,row.Level,x,y,Json(units),origin,now,b.ExpiresMs,LocalWorldPveSettings.Current?.Revision??C.Revision);
        WorldObjectRegistry.Create(db,tx,WorldObjectKind.Npc,null,x,y,row.Radius,BarbarianPayload(b,now),id);
        return b;
    }
    // ---------------------------------------------------------------- report statistics (419 ApiReportL1StatReq)
    // BattleReport.ls proto 36/2: the statistics button (shown with StatShowType 1 and DyConst Report_Stat_Show V 1) sends
    // 419 {Id = MailDatas.Id (the report body's "Id"), GsId, Identity = battle.Atk.attack_idt_key, Viewer, Role, Source}; 36/2/0 decodes ApiReportAck.Data as JSON and opens
    // BattleReportBuffPageStatistics with it when it is a table. The page iterates statistics.SelfBattleStat / OpsBattleStat
    // (entries {Key 1 MainSkill | 2 AssitSkill | 3 Talent | 4 Equipment | 5 WarBook, Src "skill", Sid = skill id as in the
    // report's HSS = skill_Skill.ID / 100 (class), Cnt, Hurt, Heal, Shield, Rage}). Own rule: one MainSkill entry per side from the stored skill state of a
    // barbarian battle (casts, skill damage, healed units); null (= previous CommAck, the callback returns early) otherwise.
    // Lookup: the report body carries "Id" = battle id (BattleReportJson, since local-world-pve-v1); older reports have no Id
    // (the client sends 0), then the Identity key "npc_<barbarian>" names the newest reported battle of the viewer on it.
    public string? ReportStatistics(long reportId,string? identity,long character)
    {
        if(Combat is null || LocalWorldPveSettings.Current?.ReportStats!=true)return null;
        var battle=reportId>0?Read(db=>Battles(db,null,"id=$1 AND character_id=$2",reportId,character).SingleOrDefault()):null;
        if(battle is null && identity is not null && identity.StartsWith("npc_",StringComparison.Ordinal) &&
           long.TryParse(identity.AsSpan(4),NumberStyles.None,CultureInfo.InvariantCulture,out var barbarian))
            battle=Read(db=>Battles(db,null,"barbarian_id=$1 AND character_id=$2 AND report_state='sent' ORDER BY id DESC LIMIT 1",barbarian,character).SingleOrDefault());
        if(battle is null)return null;
        // Own rule (restcd-004): one MainSkill row per side, attributed to the side's main commander:
        // Hurt = units this side killed in the battle (barbarian: killed barbarians; NPC: wounded + dead player units),
        // Heal = units its skill healed, Rage = rage gained (casts x skill rage cost + rage left at the end; 0 without skills),
        // Cnt = skill casts, Shield 0 (no shields locally). Sid = active skill class (cast skill, else the commander's first skill).
        long killedBar=Math.Max(0,battle.BarStart.Values.Sum()-battle.BarUnits.Values.Sum());
        long killedOwn=battle.PlayerWounded.Values.Sum()+battle.PlayerDead.Values.Sum();
        var march=Get(battle.MarchId);
        var mainSkill=march?.Heroes.FirstOrDefault(h=>h.Label==1)?.Skills?.OfType<System.Text.Json.Nodes.JsonObject>()
            .OrderBy(x=>x["Id"]?.GetValue<int>()??0).Select(x=>x["SkillId"]?.GetValue<long>()??0).FirstOrDefault(x=>x>0)??0;
        var row=C.ByRowId(battle.BarbarianRow);
        long npcSkill=row is null?0:C.Skills?.Npc(row.HeroId,row.HeroStar).Active?.Class??0;
        System.Text.Json.Nodes.JsonObject Side(LocalSkillState? s,long kills,long fallbackSid)
        {
            var sid=fallbackSid>0?fallbackSid:s is {LastSkill:>0}?s.LastSkill/100:0; // the report's HSS id first (row "Fähigkeit 1")
            // UIObjectBattleReportBuffPageStatistics: proto 0 indexes SelfBattleStat[<category Key>] (MainSkill, AssitSkill,
            // Talent, Equipment, WarBook); proto 3 maps the list entries by Sid; proto 5 (BuildNormalSkillData) matches
            // Sid == skill_info[i].SkillId (the report's HSS) and reads the column keys Cnt, Hurt, Heal, Shield, Rage.
            var main=new System.Text.Json.Nodes.JsonArray();
            if(sid>0)main.Add(new System.Text.Json.Nodes.JsonObject{["Src"]="skill",["Sid"]=sid,["Cnt"]=s?.Casts??0,["Hurt"]=kills,
                ["Heal"]=s?.Healed??0,["Shield"]=0,["Rage"]=s is null?0:(long)Math.Round(s.Casts*s.RageMax+s.Rage)});
            return new System.Text.Json.Nodes.JsonObject{["MainSkill"]=main,["AssitSkill"]=new System.Text.Json.Nodes.JsonArray(),
                ["Talent"]=new System.Text.Json.Nodes.JsonArray(),["Equipment"]=new System.Text.Json.Nodes.JsonArray(),["WarBook"]=new System.Text.Json.Nodes.JsonArray()};
        }
        return new System.Text.Json.Nodes.JsonObject{["SelfBattleStat"]=Side(battle.Skills?.P,killedBar,mainSkill),
            ["OpsBattleStat"]=Side(battle.Skills?.E,killedOwn,npcSkill)}.ToJsonString();
    }

    // TEST AID worldPve.testMidpointBarbarian: keeps one live barbarian (origin test-midpoint) at the midpoint of the two
    // characters' castles; first free point of the midpoint and +-6/12 world units around it. Troops = original x troopFactor.
    private int EnsureTestMidpointBarbarian(NpgsqlConnection db,NpgsqlTransaction tx,long now)
    {
        if(LocalWorldPveSettings.Current?.TestMidpoint is not { } t || !C.Barbarians.TryGetValue(t.Level,out var row))return 0;
        if((long)Scalar(db,tx,"SELECT count(*) FROM local_barbarians WHERE origin='test-midpoint' AND removed_ms IS NULL",[])!>0)return 0;
        var a=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(t.CharacterA));var b=WorldObjectRegistry.Get(db,tx,WorldCharIds.Castle(t.CharacterB));
        if(a is null || b is null)return 0;
        var (mx,my)=((a.X+b.X)/2,(a.Y+b.Y)/2);
        foreach(var (dx,dy) in new[]{(0,0),(6,0),(-6,0),(0,6),(0,-6),(12,0),(-12,0),(0,12),(0,-12)})
        {
            var x=Math.Round(mx+dx);var y=Math.Round(my+dy);
            if(!WorldGrid.Inside(x,y) || WorldObjectRegistry.Query(db,tx,WorldRect.Around(x,y,3)).Any(o=>WorldCastlePlacement.Distance(o.X,o.Y,x,y)<3))continue;
            var scaled=row with{Units=row.Units.Select(u=>u with{Count=Math.Max(1,(long)Math.Round(u.Count*t.TroopFactor))}).ToArray()};
            var spawned=SpawnBarbarianRow(db,tx,"test-midpoint",x,y,scaled,now);
            _logger?.LogInformation("Test midpoint barbarian {Id} level {Level} ({Units} units) at client X:{CX} Y:{CY} (world {X},{Y}) between characters {A} and {B}",
                spawned.Id,t.Level,spawned.Units.Values.Sum(),ClientCoordinate(x),ClientCoordinate(y),x,y,t.CharacterA,t.CharacterB);
            return 1;
        }
        return 0;
    }

    // Explicit placement of one event barbarian (component checks).
    public LocalBarbarian SpawnEventBarbarianAt(double x,double y,int rowId)=>Run(db=>
    {
        using var tx=db.BeginTransaction();Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",BarbarianLock);
        var b=SpawnBarbarianRow(db,tx,"explicit",x,y,C.ByRowId(rowId)??throw new KeyNotFoundException("Event row "+rowId),NowMs);tx.Commit();return b;
    });
    // local-world-pve-v1 "multiAttack": several marches may fight the same barbarian at once (shared remaining troops).
    private static bool MultiAttack=>LocalWorldPveSettings.Current?.MultiAttack==true;

    // ---------------------------------------------------------------- AP purchase (907 BuyPveAPReq, 908 ApiPveAPCostNtf)
    // Own rule (worldPve.apPurchase): per UTC day one free purchase (+FreeAp, shown by the client as the free row while
    // PveAPCost.Free is true) and any number of gem purchases (+GemAp each) for GemCostBase + GemCostStep x (gem purchases
    // of the day), at most GemCostMax. Purchases by commander event (HeroId) are refused (no hero AP events locally).
    public const string ApPurchaseSql="""
        CREATE TABLE IF NOT EXISTS local_world_pve_ap_buys(
          id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
          utc_day integer NOT NULL,free boolean NOT NULL,gems bigint NOT NULL CHECK(gems>=0),ap integer NOT NULL CHECK(ap>0),
          ap_before double precision NOT NULL,created_ms bigint NOT NULL,rule_revision text NOT NULL);
        CREATE INDEX IF NOT EXISTS local_world_pve_ap_buys_day ON local_world_pve_ap_buys(character_id,utc_day);
        """;
    private bool _apSchema;
    private void ApSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        if(_apSchema)return;
        Exec(db,tx,"SELECT pg_advisory_xact_lock($1)",CombatSchemaLock);Exec(db,tx,ApPurchaseSql);_apSchema=true;
    }
    private static int UtcDay(long ms)=>(int)(ms/86_400_000L);
    public sealed record LocalApCost(long Cost,long Target,bool Free,long FreeAp);
    private LocalApCost ApCost(NpgsqlConnection db,NpgsqlTransaction tx,LocalApPurchaseSettings s,long character,long now)
    {
        ApSchema(db,tx);
        var day=UtcDay(now);
        var freeUsed=Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_world_pve_ap_buys WHERE character_id=$1 AND utc_day=$2 AND free)",character,day) is true;
        var bought=(long)Scalar(db,tx,"SELECT count(*) FROM local_world_pve_ap_buys WHERE character_id=$1 AND utc_day=$2 AND NOT free",character,day)!;
        var cost=Math.Min((long)s.GemCostMax,s.GemCostBase+s.GemCostStep*bought);
        return new(cost,s.GemAp,!freeUsed && s.FreeAp>0,s.FreeAp);
    }
    // ApiPveAPCostNtf (PveHandler.HandlePveApCostNtf proto 14: ApBuyCost, ApBuyGet, ApFree); null when the rule is off.
    public Dictionary<string,object?>? ApCostFields(long character)
    {
        if(Combat is null || LocalWorldPveSettings.Current?.ApPurchase is not { } s)return null;
        var c=Run(db=>{using var tx=db.BeginTransaction();var r=ApCost(db,tx,s,character,NowMs);tx.Commit();return r;});
        return new(){["Cost"]=c.Cost,["Target"]=c.Target,["Free"]=c.Free,["HeroIds"]=Array.Empty<object>()};
    }
    public sealed record LocalApPurchase(int Code,bool Free,long Gems,int Ap,double Before,double After);
    // 907: Code Ok with the booked purchase, otherwise Forbidden (rule off, hero purchase, free already used, gems missing).
    public LocalApPurchase BuyActionPoints(long character,bool free,int heroId)
    {
        if(Combat is null || LocalWorldPveSettings.Current?.ApPurchase is not { } s || heroId!=0)return new(Forbidden,free,0,0,0,0);
        return Run(db=>
        {
            using var tx=db.BeginTransaction();var now=NowMs;
            Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
            var c=ApCost(db,tx,s,character,now);
            if(free && !c.Free){tx.Rollback();return new LocalApPurchase(Forbidden,free,0,0,0,0);}
            var gems=free?0:c.Cost;
            if(gems>0 && Exec(db,tx,"UPDATE resources SET amount=amount-$2 WHERE character_id=$1 AND kind='gems' AND amount>=$2",character,gems)!=1)
            {tx.Rollback();return new LocalApPurchase(Forbidden,free,0,0,0,0);}
            var ap=free?s.FreeAp:s.GemAp;
            var (before,after)=AddActionPoints(db,tx,character,ap);
            Exec(db,tx,"INSERT INTO local_world_pve_ap_buys(character_id,utc_day,free,gems,ap,ap_before,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8)",
                character,UtcDay(now),free,gems,ap,before,now,LocalWorldPveSettings.Current!.Revision);
            Audit(db,tx,character,"local_world_pve_ap_buy",$"free:{free},gems:{gems},ap:{ap},before:{before.ToString(CultureInfo.InvariantCulture)}",now);
            tx.Commit();return new LocalApPurchase(Ok,free,gems,ap,before,after);
        });
    }
}

// Gateway part of local-world-pve-v1: 907 ApiBuyPveAPReq (PveHandler proto 17; callers UIObjectActionPointExchange,
// UIObjectItemAPUse). Reply order: ApiResourceNtf (gems) -> ApiPVEInfoNtf -> ApiPveAPCostNtf -> ApiCommAck{907}.
public sealed class LocalWorldPveWire(LocalMarchService service)
{
    private VersionedProtocolAdapter P=>service.Protocol;
    public byte[] BuyAp(IReadOnlyDictionary<string,object?> f,long character)
    {
        var free=f.GetValueOrDefault("Free") is true;var hero=f.GetValueOrDefault("HeroId") is int h?h:0;
        var r=service.BuyActionPoints(character,free,hero);
        using var output=new MemoryStream();
        if(r.Code==LocalMarchService.Ok)
        {
            var values=service.Balances(character);
            output.Write(P.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=values.Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.Value}).ToArray()}));
            output.Write(P.Frame("ApiPVEInfoNtf",service.PveInfoFields(service.PveInfo(character))));
        }
        if(service.ApCostFields(character) is { } cost)output.Write(P.Frame("ApiPveAPCostNtf",cost));
        output.Write(P.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=907,["Code"]=r.Code}));
        return output.ToArray();
    }
    // 419 ApiReportL1StatReq: ApiReportAck{Data = statistics JSON} for a stored barbarian battle report, else null.
    public byte[]? ReportStat(IReadOnlyDictionary<string,object?> f,long character)=>
        service.ReportStatistics(f.GetValueOrDefault("Id") is long id?id:0,f.GetValueOrDefault("Identity") as string,character) is { } json
            ?P.Frame("ApiReportAck",new Dictionary<string,object?>{["Data"]=System.Text.Encoding.UTF8.GetBytes(json)}):null;
    // ApiDyConstNtf replaces the whole client DyConst table (LocalScoutService.Discovery): with worldPve.reportStats the
    // login frame carries Report_Stat_Show V 1 (BattleReport.ls proto 36 shows the statistics button) plus the given consts.
    public static byte[] MergeDyConst(VersionedProtocolAdapter protocol,byte[] other)
    {
        if(LocalWorldPveSettings.Current?.ReportStats!=true)return other;
        var consts=new List<object>();
        if(other.Length>0 && protocol.TryDecodeFrame(other,out var frame,out _) && frame?.Fields?.GetValueOrDefault("Consts") is System.Collections.IEnumerable e)
            consts.AddRange(e.Cast<object>().Where(c=>c is IReadOnlyDictionary<string,object?> d && d.GetValueOrDefault("K") as string!="Report_Stat_Show"));
        consts.Add(new Dictionary<string,object?>{["K"]="Report_Stat_Show",["V"]=1L});
        return protocol.Frame("ApiDyConstNtf",new Dictionary<string,object?>{["Consts"]=consts.ToArray()});
    }
    // Sent with every 8030 PVEInfo answer (login and AP popup) so the exchange popup shows cost/amount/free row.
    public byte[] CostNtf(long character)=>service.ApCostFields(character) is { } cost?P.Frame("ApiPveAPCostNtf",cost):[];
}
