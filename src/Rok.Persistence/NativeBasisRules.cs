using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rok.Persistence;

// A provenance-bearing snapshot of the current test basis, not an assertion
// that the original game's undiscovered server rules have been recovered.
public sealed record NativeBasisRules(string ClientBuild,string Revision,string Verification,string Source,
    string Scope,MarchRules March,FarmRules Farm,string[] UnresolvedOriginalRuleAreas)
{
    // Null is omitted to retain byte-identical v1 canonical snapshots/hashes.
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public MarchMovementRules? Movement {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public NativeBuildingRuleSet? Buildings {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public BuildingExecutionPolicy? BuildingExecution {get;init;}
    [JsonIgnore(Condition=JsonIgnoreCondition.WhenWritingNull)] public NativeTechniqueRuleSet? Techniques {get;init;}
    public static readonly JsonSerializerOptions JsonOptions=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase,PropertyNameCaseInsensitive=true};
    // Null sections stay omitted so every earlier revision keeps its exact bytes
    // and hash. Row dictionaries are canonicalised because PostgreSQL jsonb and
    // a rebuilt snapshot must not change the rule checksum.
    [JsonIgnore] public string Json=>JsonSerializer.Serialize(this with{
        Buildings=Buildings?.CanonicalCopy(),Techniques=Techniques?.CanonicalCopy()},JsonOptions);
    [JsonIgnore] public string Sha256=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json))).ToLowerInvariant();
    public static NativeBasisRules Load(string path)
    {
        var value=JsonSerializer.Deserialize<NativeBasisRules>(File.ReadAllText(path),JsonOptions)??throw new InvalidDataException("Missing game rules");
        value.Validate();return value;
    }
    public void Validate()
    {
        if(ClientBuild!="1.1.12.20" || string.IsNullOrWhiteSpace(Revision) || Revision.Length>100 ||
            string.IsNullOrWhiteSpace(Source) || Verification!="local-prototype" || March is null || Farm is null ||
            March.MinUnits<1 || March.OutboundMs<1 || March.GatherMs<1 || March.ReturnMs<1 ||
            March.OutboundMs>86_400_000 || March.GatherMs>86_400_000 || March.ReturnMs>86_400_000 ||
            March.FoodReward<0 || March.FoodReward>int.MaxValue || Farm.WoodCost<0 || Farm.BuildMs<0 ||
            Farm.BuildMs>86_400_000 || Farm.FoodPerHour<1 || Farm.FoodPerHour>int.MaxValue ||
            Farm.FoodCapacity<1 || Farm.FoodCapacity>int.MaxValue || Farm.MinHarvest<1 || Farm.MinHarvest>Farm.FoodCapacity)
            throw new InvalidDataException("Invalid or unsupported native basis rule snapshot");
        Movement?.Validate();
        Buildings?.Validate();
        BuildingExecution?.Validate();
        Techniques?.Validate();
        if(BuildingExecution is not null && Buildings is null)throw new InvalidDataException("Building execution requires original typed building data");
    }
    // Historical v1 is retained for migration controls. v2 motion uses a
    // proved original forecast; gather/reward/return policy remain local.
    // Other displayed changes still need an original dynamic-update path.
    public void RequireAcceptedClientDisplay()
    {
        Validate();
        var legacy=Movement is null && March==new MarchRules(8,4000,5000,4000,50);
        var measured=Movement==MarchMovementRules.VerifiedBaseline && March==new MarchRules(8,23530,5000,23530,50);
        if((!legacy && !measured) || Farm!=new FarmRules(100,2000,400,4000,66))
            throw new InvalidDataException("Client display compatibility is unverified for changed basis rules");
        if(Buildings?.Overrides.Length>0)
            throw new InvalidDataException("Configured building overrides require matching native server action acceptance before activation");
        if(BuildingExecution is {MaxActive:not 1})throw new InvalidDataException("Changed builder presentation requires native acceptance");
        if(Techniques is {Execution.MaxActive:not 1})throw new InvalidDataException("Changed research queue presentation requires native acceptance");
    }
}
public sealed record MarchRules(int MinUnits,long OutboundMs,long GatherMs,long ReturnMs,long FoodReward);
public sealed record FarmRules(long WoodCost,long BuildMs,long FoodPerHour,long FoodCapacity,long MinHarvest);

public sealed record BuildingExecutionPolicy(int MaxActive,string Verification,string Source)
{
    public void Validate()
    {
        if(MaxActive is <1 or >128 || Verification!="local-test-policy" || string.IsNullOrWhiteSpace(Source))
            throw new InvalidDataException("Explicit local construction capacity provenance required");
    }
}

public sealed record MarchMovementRules(int HeroId,int HeroLevel,int SkillId,int UnitId,int Schema,
    double EffectiveUnitSpeed,double Scale,string Verification,string Source,string SourceSha256,
    string ArrivalRounding,string ReturnPolicy)
{
    public static readonly MarchMovementRules VerifiedBaseline=new(14,1,33,1,0,85,100,"native-client-runtime",
        "evidence/native-movement-acceptance-20260926.json","b5b9c10287f9f64ba9ea3628d4249852ee4721bb5088eda4eb872717ac1d3140",
        "ceil-millisecond-local","same-speed-local");
    [JsonIgnore] public float WireSpeed=>(float)(EffectiveUnitSpeed/Scale);
    public void Validate()
    {
        if(HeroId<1 || HeroLevel<1 || SkillId<1 || UnitId<1 || Schema<0 ||
            !double.IsFinite(EffectiveUnitSpeed) || EffectiveUnitSpeed<=0 || EffectiveUnitSpeed>1_000_000 ||
            !double.IsFinite(Scale) || Scale<=0 || Scale>1_000_000 || !float.IsFinite(WireSpeed) || WireSpeed<=0 ||
            string.IsNullOrWhiteSpace(Verification) || string.IsNullOrWhiteSpace(Source) ||
            SourceSha256.Length!=64 || !SourceSha256.All(Uri.IsHexDigit) ||
            ArrivalRounding!="ceil-millisecond-local" || ReturnPolicy!="same-speed-local")
            throw new InvalidDataException("Invalid captured march movement rules");
    }
    public long TravelMilliseconds(double distance)
    {
        Validate();
        var result=Math.Ceiling(distance/(EffectiveUnitSpeed/Scale)*1000);
        if(!double.IsFinite(distance) || distance<=0 || !double.IsFinite(result) || result is <1 or >86_400_000)
            throw new ArgumentOutOfRangeException(nameof(distance));
        return checked((long)result);
    }
}
