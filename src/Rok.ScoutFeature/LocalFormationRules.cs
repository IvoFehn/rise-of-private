using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Rok.ProtocolInputs;

// Own rule local-formation-v1 (docs/local-rules/formation.md). Formation choice of a commander
// (HeroInfo.Formation, original HeroFormationHandler.ReqWearWarBook -> ApiOnWarBooksReq 4914),
// the formation selection of the Formation building (ApiGet/SetFormationSelectReq 5173/5175) and
// empty war-book state. Formation data come from the original table formation_formation; the
// client unlocks all of it only with HeroKvkState >= 2 (own rule local-hero-kvk-v1).
public sealed record LocalFormationSettings(bool Enabled,string Revision,int BuildingType,bool MarchFormation,int MaxSelection,string Sha256)
{
    private static readonly string[] Fields=["enabled","revision","documentation","buildingType","marchFormation","maxSelection"];
    // Optional switches of the follow-up rules (docs/local-rules/formation.md, default off): war books
    // (local-warbooks-v1), formation/war-book bonuses in battle (local-formation-combat-v1), hero travel (local-hero-travel-v1).
    // local-warbook-upgrades-v1: engrave / convert / sharpen (needs warBooks).
    // local-formation-dispatch-v1: dispatch (Formation building level 10+), its test duration factor (0 < f <= 1,
    // default 1 = original TimeCost) and the dispatch points per chest (OneGiftPoint, default 5).
    private static readonly string[] Optional=["warBooks","combatBonus","travel","warBookUpgrades","dispatch","dispatchTimeFactor","dispatchChestPoints","warBookRest"];
    // local-warbook-rest-v1 (feature/rest-b12-b15, needs warBooks): war-book pages, guarantee, event gacha, gamble, type converter,
    // fragment combine, special (inscription) shop, shop refresh, gem/ticket hero travel (docs/local-rules/formation.md section 19).
    public bool WarBookRest {get;init;}
    public bool WarBooks {get;init;}
    public bool CombatBonus {get;init;}
    public bool Travel {get;init;}
    public bool WarBookUpgrades {get;init;}
    public bool Dispatch {get;init;}
    public double DispatchTimeFactor {get;init;}=1;
    public int DispatchChestPoints {get;init;}=LocalFormationDispatchRules.DefaultChestPoints;
    public static LocalFormationSettings? Load(JsonElement root)
    {
        if(!root.TryGetProperty("formation",out var e))return null;
        var names=e.ValueKind==JsonValueKind.Object?e.EnumerateObject().Select(p=>p.Name).ToArray():[];
        if(e.ValueKind!=JsonValueKind.Object || names.Distinct(StringComparer.Ordinal).Count()!=names.Length || Fields.Any(f=>!names.Contains(f,StringComparer.Ordinal)) ||
           names.Any(n=>!Fields.Contains(n,StringComparer.Ordinal) && !Optional.Contains(n,StringComparer.Ordinal)))
            throw new InvalidDataException("Exact formation settings required");
        var revision=e.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-formation-",StringComparison.Ordinal))throw new InvalidDataException("formation.revision must start with local-formation-");
        static bool B(JsonElement e,string name)=>e.TryGetProperty(name,out var v) && v.GetBoolean();
        var settings=new LocalFormationSettings(e.GetProperty("enabled").GetBoolean(),revision,e.GetProperty("buildingType").GetInt32(),
            e.GetProperty("marchFormation").GetBoolean(),e.GetProperty("maxSelection").GetInt32(),
            Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(e.GetRawText()))).ToLowerInvariant())
            {WarBooks=B(e,"warBooks"),CombatBonus=B(e,"combatBonus"),Travel=B(e,"travel"),WarBookUpgrades=B(e,"warBookUpgrades"),Dispatch=B(e,"dispatch"),WarBookRest=B(e,"warBookRest"),
             DispatchTimeFactor=e.TryGetProperty("dispatchTimeFactor",out var factor)?factor.GetDouble():1,
             DispatchChestPoints=e.TryGetProperty("dispatchChestPoints",out var points)?points.GetInt32():LocalFormationDispatchRules.DefaultChestPoints};
        // const_pb.Formation = 46; ReqSetFormationSelect sends at most three ids (loop 1..3, Lua line 2659).
        if(settings.BuildingType!=46 || settings.MaxSelection is <1 or >3)throw new InvalidDataException("Formation settings out of range");
        // Hero travel draws war books: it needs the war-book store.
        if(settings.Travel && !settings.WarBooks)throw new InvalidDataException("formation.travel requires formation.warBooks");
        if(settings.WarBookUpgrades && !settings.WarBooks)throw new InvalidDataException("formation.warBookUpgrades requires formation.warBooks");
        if(settings.WarBookRest && !settings.WarBooks)throw new InvalidDataException("formation.warBookRest requires formation.warBooks");
        // Dispatch rewards are war books (local-warbooks-v1); factor and chest points only with dispatch.
        if(settings.Dispatch && !settings.WarBooks)throw new InvalidDataException("formation.dispatch requires formation.warBooks");
        if(!settings.Dispatch && (e.TryGetProperty("dispatchTimeFactor",out _) || e.TryGetProperty("dispatchChestPoints",out _)))
            throw new InvalidDataException("formation.dispatchTimeFactor/dispatchChestPoints require formation.dispatch");
        if(!(settings.DispatchTimeFactor>0 && settings.DispatchTimeFactor<=1) || settings.DispatchChestPoints is <1 or >100)
            throw new InvalidDataException("formation.dispatchTimeFactor must be in (0,1], dispatchChestPoints in 1..100");
        return settings;
    }
}

public sealed class LocalFormationRules
{
    // .ErrorCode values of the original schema.
    public const int FormationNotFound=7020,WarBookCanNotSlot=7021,HeroNotHome=7022,FormationLevelLimit=7023,WarBookTrinketDup=7024,KvkStatusLimit=7025,
        WarBookNotFound=7027,FormationNotOpen=7029,WarBookNotSuit=7030,
        HeroNotFound=155,BadParam=4;
    // HeroFormationHandler proto 76 IsEnableFormation / proto 78 IsOnFormationKVKState.
    public const int MinHeroKvkState=2;
    public sealed record Row(int Id,bool Show,int HeroLevel,int KvkStatus,int FormationLevel,int FormationClass,long Power)
    {
        // formation_formation BuffType1..4/BuffValue1..4 (0 = unused slot).
        public (int Type,double Value)[] Buffs {get;init;}=[];
    }
    public LocalFormationSettings Settings {get;}
    public IReadOnlyDictionary<int,Row> Rows {get;}
    public LocalFormationRules(VerifiedNativeRuleInput input,LocalFormationSettings settings):this(input.Table("formation_formation"),settings){}
    public LocalFormationRules(IEnumerable<Dictionary<string,JsonElement>> rows,LocalFormationSettings settings)
    {
        Settings=settings;
        Rows=rows.Select(r=>new Row(I(r,"ID"),I(r,"Show")==1,I(r,"HeroLevel"),I(r,"KvkStatus"),I(r,"FormationLevel"),I(r,"FormationClass"),r["Power"].GetInt64())
            {Buffs=Enumerable.Range(1,4).Select(n=>(I(r,"BuffType"+n),r["BuffValue"+n].GetDouble())).Where(b=>b.Item1>0).ToArray()}).ToDictionary(r=>r.Id);
        if(Rows.Count==0 || !Rows.ContainsKey(1))throw new InvalidDataException("Original formation_formation required");
        // local-warbook-rest-v1: formation_formation.BigAffixItemId (big guarantee reward of a formation, 0 = none).
        BigAffixItem=rows.Where(r=>r.ContainsKey("BigAffixItemId")).ToDictionary(r=>I(r,"ID"),r=>I(r,"BigAffixItemId"));
        static int I(Dictionary<string,JsonElement> r,string k)=>checked((int)r[k].GetInt64());
    }
    public IReadOnlyDictionary<int,int> BigAffixItem {get;}=new Dictionary<int,int>();

    // HeroFormationHandler.InitFormation (proto 47): AllFormations = rows with ID != 0 and Show == 1.
    public bool Selectable(int id)=>id>0 && Rows.TryGetValue(id,out var row) && row.Show;

    // Preconditions shared by every formation command (own rule: the client checks the same before sending).
    public void RequireOpen(int heroKvkState,int buildingLevel)
    {
        if(heroKvkState<MinHeroKvkState)throw new LocalCommanderDeniedException(FormationNotOpen,"hero-kvk-state-below-2");
        if(buildingLevel<1)throw new LocalCommanderDeniedException(FormationNotOpen,"formation-building-absent"); // HasFormationBuilding (proto 142)
    }

    // ApiOnWarBooksReq / ApiSaveFormationArchive on one commander document. War books are not
    // implemented: every non-empty WarBookId is unknown (WarBookNotFound). activate=false only
    // stores the formation archive entry (ApiSaveFormationArchive), activate=true also makes the
    // formation the commander's active one (HeroInfo.Formation.Formation).
    // warBook (local-warbooks-v1, null when war books are off): resolves a requested war book for a slot of this
    // formation and returns its SingleWarBook document (already validated and owned by this commander).
    public JsonObject Apply(JsonObject hero,int formation,IReadOnlyList<(int Slot,string WarBookId)> slots,bool activate,int heroKvkState,
        Func<string,int,int,JsonObject>? warBook=null)
    {
        if(!Selectable(formation))throw new LocalCommanderDeniedException(FormationNotFound,"formation-not-selectable");
        var row=Rows[formation];
        if(row.KvkStatus>heroKvkState)throw new LocalCommanderDeniedException(KvkStatusLimit,"formation-kvk-status");
        if(LocalCommanderRules.Int(hero,"Level")<row.HeroLevel)throw new LocalCommanderDeniedException(FormationLevelLimit,"hero-level-below-formation");
        RequireHome(hero);
        if(slots.Any(s=>s.Slot is <1 or >4) || slots.Select(s=>s.Slot).Distinct().Count()!=slots.Count)throw new LocalCommanderDeniedException(BadParam,"war-book-slot");
        if(warBook is null && slots.Any(s=>s.WarBookId.Length>0))throw new LocalCommanderDeniedException(WarBookNotFound,"war-books-not-implemented");
        var filled=slots.Where(s=>s.WarBookId.Length>0).OrderBy(s=>s.Slot).ToArray();
        if(filled.Select(s=>s.WarBookId).Distinct(StringComparer.Ordinal).Count()!=filled.Length)throw new LocalCommanderDeniedException(WarBookTrinketDup,"war-book-twice");
        var books=filled.Select(s=>(s.Slot,Book:warBook!(s.WarBookId,s.Slot,formation))).ToArray();
        var current=hero["Formation"] as JsonObject??new JsonObject();
        var archive=current["Archive"] as JsonArray??new JsonArray();
        var kept=archive.Where(a=>a?["Formation"]?.GetValue<int>()!=formation).Select(a=>a!.DeepClone()).ToList();
        var entry=new JsonObject{["Formation"]=formation};
        // FormationArchive.Archive (BuildWarBookArchive, proto 8): slot -> war book id of this formation.
        if(filled.Length>0)entry["Archive"]=new JsonArray(filled.Select(s=>(JsonNode)new JsonObject{["Slot"]=s.Slot,["WarBookId"]=s.WarBookId}).ToArray());
        kept.Add(entry);
        // Formation is always set (0 = none): UIObjectHeroSystem.SetForamtionShow (proto 25, Lua line 882) compares
        // formationInfo.formationId <= 0 for every present HeroInfo.Formation; a missing id would be a nil comparison.
        var active=activate?formation:current["Formation"]?.GetValue<int>()??0;
        var result=new JsonObject{["Formation"]=active};
        // HeroFormation.WarBooks (BuildHeroWarBooks, proto 3): the worn war books of the active formation.
        if(activate && books.Length>0)
            result["WarBooks"]=new JsonArray(books.Select(b=>(JsonNode)new JsonObject{["WarBook"]=b.Book.DeepClone(),["Slot"]=b.Slot}).ToArray());
        else if(!activate && current["WarBooks"] is JsonArray worn && worn.Count>0)result["WarBooks"]=worn.DeepClone();
        result["Archive"]=new JsonArray(kept.OrderBy(a=>a!["Formation"]!.GetValue<int>()).ToArray());
        hero["Formation"]=result;
        return new JsonObject{["HeroId"]=LocalCommanderRules.Id(hero),["Formation"]=active,["Archived"]=formation};
    }

    // ApiUnFormationHeroReq: the commander leaves its formation (archive entries stay).
    public JsonObject Remove(JsonObject hero)
    {
        RequireHome(hero);
        if(hero["Formation"] is JsonObject current)
        {
            // Formation id stays present as 0 (see Apply); without archive entries the whole message goes.
            current["Formation"]=0;current.Remove("WarBooks");
            if(current["Archive"] is not JsonArray {Count:>0})hero.Remove("Formation");
        }
        return new JsonObject{["HeroId"]=LocalCommanderRules.Id(hero),["Formation"]=0};
    }

    // HeroState: 0 Nil, 1 Home (same rule as local-equipment-v1, GSWarBookHeroNotHome).
    private static void RequireHome(JsonObject hero)
    {if(hero["State"] is { } s && s.GetValue<int>() is not (0 or 1))throw new LocalCommanderDeniedException(HeroNotHome,"hero-not-home");}

    // ApiSetFormationSelectReq: up to MaxSelection distinct selectable formations.
    public int[] Selection(IReadOnlyList<int> ids)
    {
        if(ids.Count>Settings.MaxSelection || ids.Distinct().Count()!=ids.Count || ids.Any(id=>!Rows.ContainsKey(id) || id<=0))
            throw new LocalCommanderDeniedException(FormationNotFound,"formation-selection");
        return ids.ToArray();
    }

    // Commander power of the active formation: formation_formation.Power (client GetHeroPower formationPower; 0 without formation).
    public long Power(JsonElement hero)
    {
        if(!hero.TryGetProperty("Formation",out var f) || f.ValueKind!=JsonValueKind.Object)return 0;
        long power=f.TryGetProperty("Formation",out var id) && id.GetInt32() is var formation && formation>0 && Rows.TryGetValue(formation,out var row)?row.Power:0;
        // local-warbooks-v1: formation_warbook.Power of every worn war book (client GetHeroPower warBookPower, Lua 5860-5863).
        if(f.TryGetProperty("WarBooks",out var worn) && worn.ValueKind==JsonValueKind.Array)
            foreach(var w in worn.EnumerateArray())
            {
                var cfg=LocalWarBookRules.ConfigId(w.GetProperty("WarBook").GetProperty("Id").GetString()??"");
                power=checked(power+(WarBookPower is { } p && p.TryGetValue(cfg,out var value)?value:throw new NotSupportedException("Worn war book without power rule")));
            }
        return power;
    }
    // local-warbooks-v1: formation_warbook ID -> Power (null: no war-book rule loaded).
    public IReadOnlyDictionary<int,long>? WarBookPower {get;set;}
    // Same formation class (client HeroFormationHandler.IsSameFormationClass, proto 61): equal ids or equal FormationClass.
    public bool SameClass(int a,int b)=>a==b || a>0 && b>0 && Rows.TryGetValue(a,out var x) && Rows.TryGetValue(b,out var y) && x.FormationClass==y.FormationClass;

    // Active formation of a commander document (0 = none).
    public static int Active(JsonObject hero)=>hero["Formation"] is JsonObject f && f["Formation"] is { } id?id.GetValue<int>():0;
}
