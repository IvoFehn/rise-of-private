using System.Globalization;
using System.Text.Json;
using Rok.CharacterInitialization;

// Documented OWN start-state rules (docs/local-rules/new-character.md):
// "new-character-v1" and the switchable "fte-skip". Both live as optional
// sections in the ROK_LOCAL_GAME_RULES file. Civilization, start commander,
// skill, civilization buff and unit replacement always come from the original
// tables; only amounts, building set/positions and FTE handling are own rules.
public sealed record NewCharacterCivilization(int Id,int HeroId,int SkillId,string BuffJson,IReadOnlyDictionary<int,int> UnitReplacements);
public sealed record NewCharacterBuilding(string Id,int Type,int Level,int X,int Y);
// WorldPlacement "tile" (default): the castle prefers the assigned spawn tile; "ring": the castle uses
// the world ring search around the verified default city (client test 2026-10-07: the city of a
// character on tile 18,28 was not drawn).
public sealed record NewCharacterSpawnRules(int TileSize,int DefaultX,int DefaultY,int Border,string WorldPlacement="tile");
public sealed record NewCharacterFteSkip(string Revision,string FteState,int CityHallLevel,NewCharacterBuilding[] Buildings);
// Own rule local-fte-v1 (docs/local-rules/fte.md): the intro is played. StartBuildings are
// added to the new-character city only when fte-skip is off (the v1 steps assume them).
public sealed record NewCharacterFte(string Revision,string TutorialVersion,bool RecordSteps,NewCharacterBuilding[] StartBuildings,
    IReadOnlyDictionary<string,long> StartResources,long? GarrisonCount,int AddHeroId,int[] TavernGoldHeroes,
    bool Scouting,int FogOpenRadiusCells,int ScoutCampType,int IntroTrainingSeconds,bool ClosedFog=true,int ClosedFogRadiusCells=0,long IntroFarmStock=0);

public sealed class NewCharacterRules
{
    public const string ClientBuild="1.1.12.20";
    public const string CityHallId="1";
    public const string FarmId="local-farm-1";
    public static NewCharacterRules? Active { get; private set; }
    public string Revision { get; }
    public IReadOnlyDictionary<string,long> Resources { get; }
    public int CityHallLevel { get; }
    public int HeroLevel { get; }
    public NewCharacterBuilding[] Buildings { get; }
    public (int UnitId,long Count)[] Garrison { get; }
    public NewCharacterSpawnRules Spawn { get; }
    public NewCharacterFteSkip? FteSkip { get; }
    public NewCharacterFte? Fte { get; }
    public IReadOnlyDictionary<int,NewCharacterCivilization> Civilizations { get; }
    private readonly HashSet<int> _startHeroes;

    private NewCharacterRules(JsonElement node,JsonElement? fte,JsonElement? play,IReadOnlyDictionary<int,NewCharacterCivilization> civilizations)
    {
        Revision=node.GetProperty("revision").GetString()??throw new InvalidDataException("New-character revision required");
        if(Revision!="new-character-v1")throw new InvalidDataException("Only own rule new-character-v1 is implemented");
        var resources=node.GetProperty("resources").EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetInt64(),StringComparer.Ordinal);
        if(!resources.Keys.Order(StringComparer.Ordinal).SequenceEqual(new[]{"food","gems","gold","stone","wood"}) || resources.Values.Any(v=>v<0))
            throw new InvalidDataException("New-character resources need explicit nonnegative food/wood/stone/gold/gems");
        Resources=resources;
        CityHallLevel=node.GetProperty("cityHallLevel").GetInt32();
        HeroLevel=node.GetProperty("heroLevel").GetInt32();
        if(CityHallLevel is <1 or >25 || HeroLevel is <1 or >60)throw new InvalidDataException("Invalid new-character levels");
        Buildings=ReadBuildings(node.GetProperty("buildings"));
        Garrison=node.GetProperty("garrison").EnumerateArray().Select(g=>(g.GetProperty("unitId").GetInt32(),g.GetProperty("count").GetInt64())).ToArray();
        // Power and the castle roster currently admit the plain T1 infantry stock only.
        if(Garrison.Length!=1 || Garrison[0].UnitId!=1 || Garrison[0].Count is <0 or >100000)throw new InvalidDataException("New-character garrison must be one bounded T1 infantry stack");
        var spawn=node.GetProperty("spawn");
        Spawn=new(spawn.GetProperty("tileSize").GetInt32(),spawn.GetProperty("defaultX").GetInt32(),spawn.GetProperty("defaultY").GetInt32(),spawn.GetProperty("border").GetInt32(),
            spawn.TryGetProperty("worldPlacement",out var placement)?placement.GetString()??"tile":"tile");
        if(Spawn.WorldPlacement is not ("tile" or "ring"))throw new InvalidDataException("newCharacter.spawn.worldPlacement must be tile or ring");
        if(Spawn.TileSize<1 || 7200%Spawn.TileSize!=0 || Spawn.Border<0 || Spawn.Border*2>=7200/Spawn.TileSize ||
           Spawn.DefaultX is <1 or >=7200 || Spawn.DefaultY is <1 or >=7200)throw new InvalidDataException("Invalid new-character spawn grid");
        if(fte is { } f && f.GetProperty("enabled").GetBoolean())
        {
            var revision=f.GetProperty("revision").GetString();
            if(revision!="fte-skip")throw new InvalidDataException("Only own rule fte-skip is implemented");
            var state=f.GetProperty("fteState");
            if(state.ValueKind!=JsonValueKind.Object || !state.GetProperty("finishTutorial").GetBoolean())throw new InvalidDataException("fte-skip needs a finished FTE_STATE object");
            FteSkip=new(revision,state.GetRawText(),f.GetProperty("cityHallLevel").GetInt32(),ReadBuildings(f.GetProperty("buildings")));
            if(FteSkip.CityHallLevel<CityHallLevel || FteSkip.CityHallLevel>25)throw new InvalidDataException("Invalid fte-skip City Hall level");
        }
        if(play is { } q && q.GetProperty("enabled").GetBoolean())
        {
            var revision=q.GetProperty("revision").GetString();
            if(revision!="local-fte-v1")throw new InvalidDataException("Only own rule local-fte-v1 is implemented");
            var version=q.GetProperty("tutorialVersion").GetString();
            // Only the v1 config (tutorial_config_v1) is served; other versions need their own steps.
            if(version!="v1")throw new InvalidDataException("local-fte-v1 serves tutorialVersion v1 only");
            var startResources=q.TryGetProperty("startResources",out var sr)?sr.EnumerateObject().ToDictionary(p=>p.Name,p=>p.Value.GetInt64(),StringComparer.Ordinal):new Dictionary<string,long>();
            if(startResources.Any(r=>!resources.ContainsKey(r.Key) || r.Value is <0 or >100_000_000))throw new InvalidDataException("local-fte-v1 start resources must override known nonnegative amounts");
            long? garrison=q.TryGetProperty("garrisonCount",out var g)?g.GetInt64():null;
            if(garrison is <0 or >100000)throw new InvalidDataException("local-fte-v1 garrison out of range");
            var scouting=q.GetProperty("scouting");
            Fte=new(revision,version,q.GetProperty("recordSteps").GetBoolean(),ReadBuildings(q.GetProperty("startBuildings")),startResources,garrison,
                q.GetProperty("addHeroId").GetInt32(),q.GetProperty("tavernGoldHeroes").EnumerateArray().Select(h=>h.GetInt32()).ToArray(),
                scouting.GetProperty("enabled").GetBoolean(),scouting.GetProperty("openRadiusCells").GetInt32(),scouting.GetProperty("scoutCampType").GetInt32(),
                q.GetProperty("introTrainingSeconds").GetInt32(),
                !scouting.TryGetProperty("closedFog",out var closedFog) || closedFog.GetBoolean(),
                scouting.TryGetProperty("closedFogRadiusCells",out var closedRadius)?closedRadius.GetInt32():0,
                q.TryGetProperty("introFarmStock",out var farmStock)?farmStock.GetInt64():0);
            if(Fte.FogOpenRadiusCells is <0 or >50 || Fte.ClosedFogRadiusCells is <0 or >199 || Fte.IntroFarmStock is <0 or >4000 || Fte.ClosedFogRadiusCells>0 && Fte.ClosedFogRadiusCells<=Fte.FogOpenRadiusCells || Fte.AddHeroId<0 || Fte.IntroTrainingSeconds is <0 or >3600)throw new InvalidDataException("Invalid local-fte-v1 values");
        }
        var ids=Buildings.Concat(ExtraBuildings).Select(b=>b.Id).ToArray();
        if(ids.Distinct(StringComparer.Ordinal).Count()!=ids.Length || ids.Contains(CityHallId))throw new InvalidDataException("Unique non-hall start building identities required");
        Civilizations=civilizations;
        _startHeroes=civilizations.Values.Select(c=>c.HeroId).ToHashSet();
    }

    private static NewCharacterBuilding[] ReadBuildings(JsonElement list)=>list.EnumerateArray().Select(b=>
    {
        var building=new NewCharacterBuilding(b.GetProperty("id").GetString()!,b.GetProperty("type").GetInt32(),b.GetProperty("level").GetInt32(),b.GetProperty("x").GetInt32(),b.GetProperty("y").GetInt32());
        // The regular city list delivers these exact legacy identities (wall,
        // barracks via StarterBuildings, farm via the tutorial farm path).
        if(building is not ({Id:"local-city-wall",Type:6} or {Id:"local-barracks-1",Type:9} or {Id:FarmId,Type:2}) || building.Level is <1 or >25)
            throw new InvalidDataException("Unsupported start building "+building.Id);
        return building;
    }).ToArray();

    // Loads the optional sections. Without a newCharacter section the feature is off.
    public static NewCharacterRules? Load(string? path,Func<string,Dictionary<string,JsonElement>[]> table)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));var root=doc.RootElement;
        if(root.GetProperty("clientBuild").GetString()!=ClientBuild)throw new InvalidDataException("Local game rules require client 1.1.12.20");
        if(!root.TryGetProperty("newCharacter",out var node))return null;
        JsonElement? fte=root.TryGetProperty("fteSkip",out var f)?f:null;
        JsonElement? play=root.TryGetProperty("fte",out var q)?q:null;
        return new(node,fte,play,ReadCivilizations(table));
    }

    public static void Install(NewCharacterRules? rules)=>Active=rules;

    public static Func<string,Dictionary<string,JsonElement>[]> CatalogueReader(string path)
    {
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        var tables=doc.RootElement.GetProperty("tables").EnumerateArray().ToDictionary(t=>t.GetProperty("name").GetString()!,t=>t.Clone(),StringComparer.Ordinal);
        return name=>
        {
            if(!tables.TryGetValue(name,out var t))throw new InvalidDataException("Missing original table: "+name);
            var columns=t.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return t.GetProperty("rows").EnumerateArray().Select(r=>columns.Select((c,i)=>(c,v:r[i])).ToDictionary(x=>x.c,x=>x.v,StringComparer.Ordinal)).ToArray();
        };
    }

    private static Dictionary<int,NewCharacterCivilization> ReadCivilizations(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        var choose=table("CivilizationChoose_Info");
        var buffs=table("civilization_CivBuff");
        var units=table("civilization_CivUnits");
        var heroes=table("hero_Hero");
        var result=new Dictionary<int,NewCharacterCivilization>();
        foreach(var row in choose)
        {
            var id=row["Id"].GetInt32();var hero=row["HeroId"].GetInt32();
            var heroRow=heroes.Single(h=>h["HeroID"].GetInt32()==hero && h["Star"].GetInt32()==1);
            var skill=heroRow["Skill1"].GetInt32();
            if(skill<1 || Enumerable.Range(2,3).Any(i=>heroRow["Skill"+i].GetInt32()!=0))throw new InvalidDataException("Start commander needs exactly one original star-1 skill");
            var buff=buffs.Single(b=>b["CivID"].GetInt32()==row["DefaultCivBuff"].GetInt32());
            var buffJson=JsonSerializer.Serialize(new
            {
                source="civilization_CivBuff",id=buff["ID"].GetInt32(),civilization=id,
                buffs=Enumerable.Range(1,4).Select(i=>new{type=buff["BuffType"+i].GetInt32(),value=buff["BuffValue"+i].GetDouble()}).Where(b=>b.type!=0).ToArray(),
                effectsApplied=false
            });
            var replacements=units.Where(u=>u["CivID"].GetInt32()==id).ToDictionary(u=>u["OriginalUnits"].GetInt32(),u=>u["TargetUnits"].GetInt32());
            result.Add(id,new(id,hero,skill,buffJson,replacements));
        }
        if(result.Count!=15 || !Enumerable.Range(1,15).All(result.ContainsKey))throw new InvalidDataException("Original civilizations 1..15 required");
        return result;
    }

    public bool IsStartHero(int heroId)=>_startHeroes.Contains(heroId);
    // fte-skip wins over local-fte-v1: a skipped intro needs no FTE start buildings.
    public bool PlaysFte=>FteSkip is null && Fte is not null;
    private NewCharacterBuilding[] ExtraBuildings=>FteSkip?.Buildings??(Fte?.StartBuildings??[]);
    public string StateRevision=>FteSkip is not null?Revision+"+"+FteSkip.Revision:Fte is not null?Revision+"+"+Fte.Revision:Revision;

    public BasicInitialState Build(int civilization)
    {
        if(!Civilizations.TryGetValue(civilization,out var civ))throw new ArgumentOutOfRangeException(nameof(civilization));
        var hall=FteSkip?.CityHallLevel??CityHallLevel;
        var buildings=new List<InitialBuilding>{new(CityHallId,BasicInitialState.CityHallKind,hall,State:1)};
        foreach(var b in Buildings.Concat(ExtraBuildings))
            // Farm timestamps are fixed placeholders; the initializer replaces them
            // with the commit time so production starts at creation, not at epoch.
            buildings.Add(b.Id==FarmId?new(b.Id,"2",b.Level,b.X,b.Y,1,0,0,0):new(b.Id,b.Type.ToString(CultureInfo.InvariantCulture),b.Level,b.X,b.Y,1));
        // local-fte-v1 (intro played): optional start amounts the client's v1 resume logic expects.
        var play=PlaysFte?Fte:null;
        var armies=Garrison.Select(g=>new InitialArmy(civ.HeroId,HeroLevel,civ.SkillId,civ.UnitReplacements.GetValueOrDefault(g.UnitId,g.UnitId),play?.GarrisonCount??g.Count)).ToArray();
        var values=new Dictionary<string,string>{["NEW_CHARACTER_CIV_BUFF"]=civ.BuffJson};
        if(FteSkip is not null)values["FTE_STATE"]=FteSkip.FteState;
        var resources=Resources.ToDictionary(k=>k.Key,k=>play is not null && play.StartResources.TryGetValue(k.Key,out var amount)?amount:k.Value);
        return new(ClientBuild,StateRevision,"own rules "+StateRevision+" (docs/local-rules/new-character.md, docs/local-rules/fte.md); originals CivilizationChoose_Info/civilization_CivBuff/civilization_CivUnits/hero_Hero",
            civilization,resources,buildings.ToArray(),armies,values);
    }

    // Plain original HeroInfo document: star 1, primary skill level 1, three
    // empty talent pages, no talents/equipment. Same shape as stored Hero14.
    public string HeroDocument(int civilization)
    {
        var civ=Civilizations[civilization];
        var pages=Enumerable.Range(0,3).Select(i=>new Dictionary<string,object?>{["PageIdx"]=i,["PageName"]="",["Talents"]=Array.Empty<object>()}).ToArray();
        return JsonSerializer.Serialize(new Dictionary<string,object?>
        {
            ["HeroId"]=civ.HeroId,["Level"]=HeroLevel,["Exp"]=0L,["Star"]=1,["StarExp"]=0L,["Locked"]=false,["State"]=1,["Awaked"]=false,
            ["CurrentPage"]=0,["TalentPoints"]=0,["Skills"]=new[]{new Dictionary<string,object?>{["Id"]=1,["SkillId"]=civ.SkillId,["Level"]=1}},["Pages"]=pages
        });
    }
}
