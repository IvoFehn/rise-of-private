using System.Text.Json;

// Own rule local-alliance-territory-v1 (docs/local-rules/alliance-territory.md): alliance fortress and
// flags on the shared world map, construction by troop marches, territory grid. Sub-section
// "territory" of the "alliance" section of config/local-game-rules.json. Absent or enabled=false =
// previous behaviour (empty building/flag lists of local-idle-requests-v1, no new tables).
public sealed record LocalAllianceTerritorySettings(string Revision,double BuildSpeedFactor,int FortressRadius,int FlagRadius,
    bool RequireAdjacentFlags,int MinObjectDistance)
{
    public static LocalAllianceTerritorySettings? Load(JsonElement alliance)
    {
        if(!alliance.TryGetProperty("territory",out var t) || !t.GetProperty("enabled").GetBoolean())return null;
        var revision=t.TryGetProperty("revision",out var r)?r.GetString()??"":"local-alliance-territory-v1";
        if(!System.Text.RegularExpressions.Regex.IsMatch(revision,"^local-alliance-territory-v[0-9]{1,4}$"))
            throw new InvalidDataException("Alliance territory revision must be local-alliance-territory-v<n>");
        var factor=t.TryGetProperty("buildSpeedFactor",out var f)?f.GetDouble():1;
        var fortress=t.GetProperty("fortressRadiusCells").GetInt32();var flag=t.GetProperty("flagRadiusCells").GetInt32();
        var distance=t.TryGetProperty("minObjectDistance",out var d)?d.GetInt32():24;
        if(!double.IsFinite(factor) || factor is <=0 or >100000)throw new InvalidDataException("Alliance territory buildSpeedFactor out of range (0..100000]");
        if(fortress is <1 or >20 || flag is <1 or >20 || distance is <0 or >500)throw new InvalidDataException("Alliance territory radii/distance out of range");
        return new(revision,factor,fortress,flag,!t.TryGetProperty("requireAdjacentFlags",out var a) || a.GetBoolean(),distance);
    }
}

// One mapbuilding_MapBuilding row (Type = .AllianceBuildingType, Num = building number of that type).
public sealed record LocalAllianceBuildingConfig(int Id,int Type,int Num,long Work,long TimeLimitSeconds,long Fund,long Food,long Wood,long Stone,long Coin,
    int Players,long Power,int PreBuilding,long Durable,long ArmyLimit,int MarchLimit,(double X,double Y)[] SpeedCurve)
{
    // Alliance warehouse costs (.ResType order of the warehouse).
    public (int Type,long Value)[] Costs=>new[]{(6,Fund),(1,Food),(2,Wood),(3,Stone),(4,Coin)}.Where(c=>c.Item2>0).ToArray();
    // Own interpretation of X1..X3/Y1..Y3: construction work per second at X troops, linear between the
    // points, capped at the last point (ArmyCntLimit = X3). Work per millisecond = this / 1000.
    public double WorkPerSecond(long troops)
    {
        if(troops<=0)return 0;
        var t=(double)troops;
        if(t<=SpeedCurve[0].X)return SpeedCurve[0].Y*t/Math.Max(1,SpeedCurve[0].X);
        for(var i=1;i<SpeedCurve.Length;i++)
            if(t<=SpeedCurve[i].X)
            {
                var (x0,y0)=SpeedCurve[i-1];var (x1,y1)=SpeedCurve[i];
                return y0+(y1-y0)*(t-x0)/Math.Max(1,x1-x0);
            }
        return SpeedCurve[^1].Y;
    }
}

public sealed class LocalAllianceTerritoryRules
{
    public const int Flag=1,Fortress=2,SubFortress=3;
    // .AlPermission values (alliance_official_player.ID).
    public const int PermissionBuildFlag=3,PermissionBuild=9,PermissionRemove=16;
    // .ErrorCode values of client 1.1.12.20.
    public const int CodeCollision=131,CodeMustIntersect=188,CodeEnemyIntersect=189,CodeNumLimit=190,CodeExist=204,CodeTypeErr=205,CodeBuildErr=207,
        CodeCfgErr=208,CodeNoBuildingForReinforce=213,CodeNoFound=214,CodePreFortress=265,CodeSameGrid=287,CodeTargetPosInvalid=314,
        CodeMarchPlayerLimit=390,CodeFundNotEnough=402,CodeCancelRemoveInCd=2002,CodeRemoveInCd=2003;
    // Client geometry: WorldMapData.TerritoryPerUnit = EnterWorldMapAck.TerritoryGridWidth (16, WorldMapSession).
    public const int CellUnits=16;
    public LocalAllianceTerritorySettings Settings { get; }
    public IReadOnlyDictionary<(int Type,int Num),LocalAllianceBuildingConfig> Buildings { get; }
    public IReadOnlyDictionary<int,LocalAllianceBuildingConfig> ById { get; }
    // alliancelevel_AllianceLevel (IsTitan 0, Level 1).Flag; AllianceBuildHandler.GetFlagMaxNum adds buff 14003.
    public int BaseFlagLimit { get; }
    public const int FlagLimitBuff=14003;
    // gdconst As_Flag_Remove_CD (seconds): delayed flag removal (AllianceBuildHandler.NeedsRemovalCooldown).
    public long FlagRemoveSeconds { get; }

    private LocalAllianceTerritoryRules(LocalAllianceTerritorySettings settings,Func<string,IEnumerable<Dictionary<string,JsonElement>>> table)
    {
        Settings=settings;
        static long L(Dictionary<string,JsonElement> r,string c)=>r.TryGetValue(c,out var v) && v.ValueKind==JsonValueKind.Number?v.GetInt64():0;
        var list=new List<LocalAllianceBuildingConfig>();
        foreach(var r in table("mapbuilding_MapBuilding"))
        {
            var type=(int)L(r,"Type");
            if(type is not (Flag or Fortress))continue; // sub fortress and resource centres are not part of local-alliance-territory-v1
            var row=new LocalAllianceBuildingConfig((int)L(r,"ID"),type,(int)L(r,"Num"),L(r,"S"),L(r,"TimeLimit"),L(r,"Fund"),L(r,"Food"),L(r,"Wood"),L(r,"Stone"),L(r,"Coin"),
                (int)L(r,"Player"),L(r,"Power"),(int)L(r,"PreBuilding1"),L(r,"Durable"),L(r,"ArmyCntLimit"),(int)L(r,"MarchCntLimit"),
                [(L(r,"X1"),L(r,"Y1")),(L(r,"X2"),L(r,"Y2")),(L(r,"X3"),L(r,"Y3"))]);
            if(row.Work<=0 || row.TimeLimitSeconds<=0 || row.Num<1 || row.ArmyLimit<=0 || row.SpeedCurve.Any(p=>p.X<=0 || p.Y<=0) ||
               row.SpeedCurve.Zip(row.SpeedCurve.Skip(1)).Any(p=>p.Second.X<=p.First.X))
                throw new InvalidDataException("Unexpected original alliance building row "+row.Id);
            list.Add(row);
        }
        Buildings=list.ToDictionary(b=>(b.Type,b.Num));ById=list.ToDictionary(b=>b.Id);
        if(!Buildings.ContainsKey((Fortress,1)) || !Buildings.ContainsKey((Flag,1)))throw new InvalidDataException("Original fortress/flag rows absent");
        BaseFlagLimit=table("alliancelevel_AllianceLevel").Single(r=>L(r,"IsTitan")==0 && L(r,"Level")==1)["Flag"].GetInt32();
        var gd=table("gdconst_const").Where(r=>r["ZoneX"].GetString()=="all" && r["Value"].ValueKind==JsonValueKind.Number)
            .GroupBy(r=>r["Key"].GetString()!).ToDictionary(g=>g.Key,g=>g.First()["Value"].GetInt64(),StringComparer.Ordinal);
        FlagRemoveSeconds=gd.TryGetValue("As_Flag_Remove_CD",out var cd)?cd:throw new InvalidDataException("Original gdconst As_Flag_Remove_CD absent");
        if(BaseFlagLimit<1 || FlagRemoveSeconds<0)throw new InvalidDataException("Unexpected original territory constants");
    }
    public static LocalAllianceTerritoryRules FromTables(Func<string,IEnumerable<Dictionary<string,JsonElement>>> table,LocalAllianceTerritorySettings settings)=>new(settings,table);

    public LocalAllianceBuildingConfig? Config(int type,int num)=>Buildings.GetValueOrDefault((type,num));
    public int RadiusCells(int type)=>type==Fortress?Settings.FortressRadius:Settings.FlagRadius;
    public static int Cell(double v)=>(int)Math.Floor(v/CellUnits);
    // Buildings stand on the centre of their territory cell (client GetAlignPos snaps to the territory grid).
    public static double CellCentre(int cell)=>cell*CellUnits+CellUnits/2.0;
    public int MaxCell=>WorldGridCells-1;
    public const int WorldGridCells=Rok.Persistence.WorldGrid.Extent/CellUnits;
    // Square of cells (2r+1)^2 around the building cell, clipped to the map.
    public IEnumerable<(int X,int Y)> Cells(int type,int cx,int cy)
    {
        var r=RadiusCells(type);
        for(var x=Math.Max(0,cx-r);x<=Math.Min(MaxCell,cx+r);x++)
            for(var y=Math.Max(0,cy-r);y<=Math.Min(MaxCell,cy+r);y++)yield return(x,y);
    }
}
