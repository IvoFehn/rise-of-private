using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Lost Kingdom season resources of the building stores (docs/local-rules/endgame.md): crystal (ResType.Crystal 9,
// building_Building column "Crystal") and Heliamber (ResType.IronOre 18, column "Amber"; client CityBuildHandler
// MakeResArray maps Amber to RES_IRON_ORE). The endgame store owns both wallets; the building stores only see
// this hook (null = the rule is off, every season cost stays refused as before).
public interface ILostLandWallet
{
    // Season building type admitted for the character now (crystal 43/44, Heliamber mines 47-50).
    bool Admits(long character,int buildingType);
    long Balance(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int resourceType);
    // Caller holds the character row lock; a negative result throws (the whole transaction rolls back).
    void Add(NpgsqlConnection db,NpgsqlTransaction tx,long character,int resourceType,long delta,long now,string reason,object detail);
    // ResourceNtf entries of the switched-on season resources (absolute balances).
    IReadOnlyList<(int Type,long Value)> Balances(long character);
}

public static class LocalLostLandResources
{
    public const int Crystal=9,Amber=18;
    public const string CostRevision="local-lostland-costs-v1";
    public static ILostLandWallet? Wallet {get;set;}
    public static bool SeasonBuilding(int type)=>type is 43 or 44 or 47 or 48 or 49 or 50;
    public static (long Crystal,long Amber) Costs(Dictionary<string,JsonElement> row)=>(row["Crystal"].GetInt64(),row["Amber"].GetInt64());
    public static bool HasCosts(Dictionary<string,JsonElement> row)=>Costs(row) is var c && (c.Crystal!=0 || c.Amber!=0);
    public static bool Admitted(long character,int type)=>SeasonBuilding(type) && Wallet?.Admits(character,type)==true;

    // Both season costs covered by the wallet (rows without season costs always are).
    public static bool Affordable(NpgsqlConnection db,NpgsqlTransaction tx,long character,Dictionary<string,JsonElement> row)
    {
        var (crystal,amber)=Costs(row);
        if(crystal<0 || amber<0)return false;
        if(crystal==0 && amber==0)return true;
        return Wallet is { } w && (crystal==0 || w.Balance(db,tx,character,Crystal)>=crystal) && (amber==0 || w.Balance(db,tx,character,Amber)>=amber);
    }
    public static void Debit(NpgsqlConnection db,NpgsqlTransaction tx,long character,Dictionary<string,JsonElement> row,long now,string reason,object detail)
    {
        var (crystal,amber)=Costs(row);
        if(crystal==0 && amber==0)return;
        var w=Wallet??throw new InvalidOperationException("Season resource cost without a Lost Kingdom wallet");
        if(crystal>0)w.Add(db,tx,character,Crystal,-crystal,now,reason,detail);
        if(amber>0)w.Add(db,tx,character,Amber,-amber,now,reason,detail);
    }
    // Captured season costs of a job ("lostLandCost"), so completion never depends on the season or the wallet.
    public static string WithTerms(string terms,Dictionary<string,JsonElement> row)
    {
        if(!HasCosts(row))return terms;
        var (crystal,amber)=Costs(row);
        var node=JsonNode.Parse(terms)!.AsObject();
        node["lostLandCost"]=new JsonObject{["revision"]=CostRevision,["crystal"]=crystal,["amber"]=amber};
        return node.ToJsonString();
    }
    public static void Validate(Dictionary<string,JsonElement> row,JsonElement terms)
    {
        var has=terms.TryGetProperty("lostLandCost",out var cost);
        if(!HasCosts(row)){if(has)throw new InvalidDataException("Season cost terms on a row without season costs");return;}
        var (crystal,amber)=Costs(row);
        if(!has || cost.GetProperty("revision").GetString()!=CostRevision || cost.GetProperty("crystal").GetInt64()!=crystal || cost.GetProperty("amber").GetInt64()!=amber)
            throw new InvalidDataException("Captured season costs changed");
    }
    // Appends the season balances to a BuildingResources dictionary ({"Res":[...]}).
    public static Dictionary<string,object?> WithBalances(Dictionary<string,object?> resources,long character)
    {
        if(Wallet is not { } w || resources.GetValueOrDefault("Res") is not object[] res || w.Balances(character) is not {Count:>0} extra)return resources;
        return new(resources){["Res"]=res.Concat(extra.Select(e=>(object)new Dictionary<string,object?>{["Type"]=e.Type,["Value"]=e.Value})).ToArray()};
    }
}
