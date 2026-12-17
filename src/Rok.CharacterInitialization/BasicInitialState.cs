using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.CharacterInitialization;

// Storage input, never an assertion of original server defaults. Callers must
// supply every value; this module contains no default city or reward template.
public sealed record InitialBuilding(string Id,string Kind,int Level,int? X=null,int? Y=null,int? State=null,
 long? BuildEndMs=null,long? ProductionNumerator=null,long? UpdatedMs=null);
public sealed record InitialArmy(int HeroId,int HeroLevel,int SkillId,int UnitId,long UnitCount);
public sealed record BasicInitialState(string ClientBuild,string Revision,string Evidence,
 int Civilization,Dictionary<string,long> Resources,InitialBuilding[] Buildings,
 InitialArmy[] Armies,Dictionary<string,string> Values)
{
 internal static readonly JsonSerializerOptions Options=new(){PropertyNamingPolicy=JsonNamingPolicy.CamelCase};
 // Storage kind of the City Hall row (buildings.id '1') read by every game store.
 public const string CityHallKind="city_hall";
 internal FrozenInitialState Freeze()
 {
  if(ClientBuild!="1.1.12.20" || !Text(Revision,100) || !Text(Evidence,500) || Civilization is <1 or >15 ||
   Resources is null || Buildings is null || Armies is null || Values is null)
   throw new ArgumentException("Invalid supplied initialization state");
  var resources=Resources.OrderBy(k=>k.Key,StringComparer.Ordinal).ToDictionary(k=>k.Key,k=>k.Value,StringComparer.Ordinal);
  if(!resources.Keys.SequenceEqual(new[]{"food","gems","gold","stone","wood"}) || resources.Values.Any(v=>v<0))
   throw new ArgumentException("Explicit nonnegative balances for all foundation resources required");
  var buildings=Buildings.ToArray();var armies=Armies.ToArray();
  var values=Values.OrderBy(k=>k.Key,StringComparer.Ordinal).ToDictionary(k=>k.Key,k=>k.Value,StringComparer.Ordinal);
  if(buildings.Length is <1 or >10000 || buildings.Any(b=>b is null || !Text(b.Id,80) || !Text(b.Kind,80) || b.Level<0 ||
   b.BuildEndMs<0 || b.ProductionNumerator<0 || b.UpdatedMs<0) || buildings.Select(b=>b.Id).Distinct().Count()!=buildings.Length ||
   buildings.Count(b=>b.Kind==CityHallKind && b.Level>0)!=1 || buildings.Count(b=>b.Kind==CityHallKind)!=1)
   throw new ArgumentException("Unique building identities and one initialized cityhall required");
  if(armies.Length>10000 || armies.Any(a=>a is null || a.HeroId<1 || a.HeroLevel<1 || a.SkillId<0 || a.UnitId<1 || a.UnitCount<0))
   throw new ArgumentException("Invalid supplied army records");
  if(values.Count>10000 || values.Any(v=>!Text(v.Key,100) || v.Value is null || Encoding.UTF8.GetByteCount(v.Value)>16384))
   throw new ArgumentException("Invalid supplied character values");
  if(values.TryGetValue("FTE_STATE",out var fte))
  {
   using var parsed=JsonDocument.Parse(fte);
   if(parsed.RootElement.ValueKind!=JsonValueKind.Object)throw new ArgumentException("FTE_STATE must be an object");
  }
  var owned=this with{Resources=resources,Buildings=buildings.OrderBy(b=>b.Id,StringComparer.Ordinal).ToArray(),Armies=armies,Values=values};
  var json=JsonSerializer.Serialize(owned,Options);
  // Deserialize once to sever all caller-owned mutable collections before I/O.
  return new(JsonSerializer.Deserialize<BasicInitialState>(json,Options)!,json,
   Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant());
 }
 private static bool Text(string? value,int max)=>!string.IsNullOrWhiteSpace(value) && value.Length<=max && !value.Any(char.IsControl);
}
internal sealed record FrozenInitialState(BasicInitialState State,string Json,string Checksum);
public sealed record CharacterInitialization(long CharacterId,int Civilization,string RuleRevision,string SnapshotChecksum,
 string SnapshotJson,long AppliedSelectionRevision,bool Created);
public sealed record InitializationNotice(long CharacterId,string PayloadJson,DateTimeOffset? AcknowledgedAt);
