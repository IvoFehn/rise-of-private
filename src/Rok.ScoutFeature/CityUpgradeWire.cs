using System.Collections;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.HospitalUpgradeV271;
using Rok.CityUpgradeV286;

namespace Rok.CityUpgradeV294;

public sealed class CityUpgradeWire(VersionedProtocolAdapter protocol,ConstructionStore construction,HospitalUpgradeStore hospitals,CityUpgradeStore cities)
{
 private readonly Dictionary<string,int> _errors=OriginalErrors();
 private static Dictionary<string,int> OriginalErrors()
 {
  using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??"./data/native-inventory/1.1.12.20/protocol-schema.json"));
  var root=doc.RootElement;
  if(root.GetProperty("clientVersion").GetString()!="1.1.12.20" || root.GetProperty("sourceArchiveSha256").GetString()!="4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff")throw new InvalidDataException("Exact original upgrade error descriptors required");
  var expected=new Dictionary<string,int>{{"OK",1},{"BadParam",4},{"ApiForbid",8},{"GsResNotEnough",110},{"GsBuildingNoFound",111},{"GsItemCntLimit",121},{"GsPreConditionErr",122}};
  var enums=root.GetProperty("enums").GetProperty(".ErrorCode");
  foreach(var item in expected)if(enums.GetProperty(item.Key).GetInt32()!=item.Value)throw new InvalidDataException("Original upgrade error descriptor drift");
  return expected;
 }
 private int Error(string reason)=>reason switch
 {
  "insufficient-upgrade-resources"=>_errors["GsResNotEnough"],
  // local-building-items-v1: original text NETWORK_ERROR_121 "Du hast nicht genügend Gegenstände."
  "insufficient-upgrade-items"=>_errors["GsItemCntLimit"],
  "original-prerequisite-unmet"=>_errors["GsPreConditionErr"],
  "owned-building-absent"=>_errors["GsBuildingNoFound"],
  _=>_errors["ApiForbid"]
 };
 private readonly HospitalUpgradeWire _hospital=new(protocol,construction,hospitals);
 private static (long Account,long Character) Owner(INativeGameStore? actor)
 {
  if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)throw new UnauthorizedAccessException("Authenticated city upgrade actor required");
  return(account,checked(actor.PlayerId-1_000_000));
 }
 // Same bidirectional Hall identity as PostgresNativeGameStore.Buildings.
 // Storage ownership stays scoped to the authenticated character.
 private static string StoredId(string wire)=>wire=="local-town-center"?"1":wire;
 private static string WireId(CityUpgradeJob job)=>job.Type==1
  ?job.Building=="1"?"local-town-center":throw new InvalidDataException("Unknown stored Hall identity")
  :job.Building;
 private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
 public bool Handles(string? api)=>_hospital.Handles(api);
 public ConstructionDelivery Snapshot(INativeGameStore? actor,long after=0,bool all=false)=>_hospital.Snapshot(actor,after,all);
 public byte[] Sync(ConstructionDelivery snapshot)=>_hospital.Sync(snapshot);
 public HospitalUpgradeDelivery UpgradeSnapshot(INativeGameStore? actor,long after=0,bool all=false)=>_hospital.UpgradeSnapshot(actor,after,all);
 public byte[] UpgradeSync(HospitalUpgradeDelivery snapshot)=>_hospital.UpgradeSync(snapshot);
 public CityUpgradeDelivery CitySnapshot(INativeGameStore? actor,long after=0,bool all=false)
 {var owner=Owner(actor);return cities.Delivery(owner.Account,owner.Character,after,all);}
 public Dictionary<string,object?> Info(CityUpgradeJob j)=>new()
 {
  ["Id"]=WireId(j),["Type"]=j.Type,["Pos"]=new Dictionary<string,object?>{["X"]=j.X,["Y"]=j.Y},
  ["Level"]=j.State=="upgrading"?j.FromLevel:j.ToLevel,["State"]=j.State=="upgrading"?2:1,
  ["EndTime"]=j.State=="upgrading"?j.Deadline:0L,["CostTime"]=j.Duration
 };
 public byte[] CitySync(CityUpgradeDelivery snapshot)=>snapshot.Jobs.Select(j=>protocol.Frame("ApiCompleteBuildingProgNtf",Info(j))).SelectMany(x=>x).ToArray();
 public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,out long? cursor)
 {
  cursor=null;var owner=Owner(actor);
  if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} f)return Ack(request.ApiId,4);
  if(request.ApiName=="ApiUpgradeBuildingReq")
  {
   if(f.GetValueOrDefault("Id") is not string id || f.GetValueOrDefault("Seckill") is not bool instant || f.TryGetValue("Discount",out var raw) && raw is not bool)return Ack(request.ApiId,4);
   // Previously admitted Hospital identities are owned construction records,
   // scoped by authenticated character, not guesses from a shared ID string.
   if(Snapshot(actor,0,true).Jobs.Any(j=>j.Type==14 && j.Building==id) &&
      (!cities.OwnsHospitalUpgrades || UpgradeSnapshot(actor,0,true).Jobs.Any(j=>j.Building==id && j.State=="upgrading")))
       return _hospital.Reply(request,actor,out cursor);
   if(id=="1")return Ack(request.ApiId,8);
   var result=cities.Begin(owner.Account,owner.Character,StoredId(id),instant,f.GetValueOrDefault("Discount") is true);
   if(!result.Success || result.Job is null)return Ack(request.ApiId,Error(result.Reason));
   var resources=LocalLostLandResources.WithBalances(((PostgresNativeGameStore)actor!).BuildingResources(owner.Character.ToString(System.Globalization.CultureInfo.InvariantCulture)),owner.Character);
   return protocol.Frame("ApiUpgradeBuildingAck",Info(result.Job)).Concat(protocol.Frame("ApiResourceNtf",resources)).ToArray();
  }
  if(request.ApiName=="ApiNewBuildingReq" && f.GetValueOrDefault("Type") is int type && type==14 &&
     CitySnapshot(actor,0,true).Jobs.Any(j=>j.Type==14))return Ack(request.ApiId,8);
  if(request.ApiName=="ApiCompleteBuildingProgReq")
  {
   if(f.GetValueOrDefault("Id") is not string id)return Ack(request.ApiId,4);
   var job=CitySnapshot(actor,0,true).Jobs.LastOrDefault(j=>WireId(j)==id);
   if(job is not null)return Ack(request.ApiId,job.State=="completed"?1:8);
  }
  return _hospital.Reply(request,actor,out cursor);
 }
 public byte[] PrepareBootstrap(byte[] bytes,INativeGameStore? actor)
 {
  var prepared=_hospital.PrepareBootstrap(bytes,actor);if(actor is not PostgresNativeGameStore)return prepared;
  using var output=new MemoryStream();var at=0;CityUpgradeDelivery? snapshot=null;
  while(at<prepared.Length)
  {
   if(!protocol.TryDecodeFrame(prepared.AsSpan(at),out var frame,out var consumed) || frame is null || consumed<=0)throw new InvalidDataException("Incomplete city bootstrap stream");
   var original=prepared.AsSpan(at,consumed);var result=original.ToArray();
   if(frame.ApiName is "ApiBuildingListNtf" or "ApiGetBuildingListAck")
   {
    var f=frame.Fields?.ToDictionary(p=>p.Key,p=>p.Value)??throw new InvalidDataException("Original city fields absent");
    if(!protocol.Frame(frame.ApiName,f).AsSpan().SequenceEqual(original))throw new InvalidDataException("Original city frame cannot roundtrip");
    if(f.GetValueOrDefault("List") is not IEnumerable list)throw new InvalidDataException("Original city list absent");
    var entries=list.Cast<object?>().ToList();snapshot??=CitySnapshot(actor,0,true);
    foreach(var j in snapshot.Jobs)
    {
     var found=entries.Select((e,i)=>(Entry:e as Dictionary<string,object?>,Index:i)).Where(e=>e.Entry?.GetValueOrDefault("Id") as string==WireId(j)).ToArray();
     // City Wall (6) and Watchtower (8) have no construction job (provisioned at 0/0, footprint 0): if a list
     // lacks them, project them from their upgrade job like the construction stage does (feature/troops-items).
     if(found.Length==0 && j.Type is 6 or 8){entries.Add(Info(j));continue;}
     if(found.Length!=1)throw new InvalidDataException("One existing city upgrade identity required");var e=found[0].Entry!;
     if(e.GetValueOrDefault("Type") is not int type || type!=j.Type || e.GetValueOrDefault("Pos") is not Dictionary<string,object?> pos || pos.GetValueOrDefault("X") is not int x || x!=j.X || pos.GetValueOrDefault("Y") is not int y || y!=j.Y)throw new InvalidDataException("Original city identity differs from captured task");
     entries[found[0].Index]=Info(j);
    }
    f["List"]=entries.ToArray();result=protocol.Frame(frame.ApiName,f);
   }
   output.Write(result);at+=consumed;
  }return output.ToArray();
 }
}
public sealed class CityUpgradeSimulation(CityUpgradeStore store,ILogger<CityUpgradeSimulation> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  // Pending-job validation can exceed the timer period. Yield before the
  // synchronous first scan so it cannot hold up native listener startup.
  await Task.Yield();
  using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(100));
  try
  {
   do
   {
    try{var count=store.AdvanceDue(stoppingToken);if(count>0)logger.LogInformation("Durable original city upgrades completed: {Count}",count);}
    catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
    catch(Exception error){logger.LogError("City upgrade retained for retry: {ErrorType}",error.GetType().Name);}
   }while(await timer.WaitForNextTickAsync(stoppingToken));
  }catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
 }
}
