using Rok.ConstructionV231;
using Rok.ConstructionV240;
using Rok.HospitalUpgradeV264;
using System.Collections;

namespace Rok.HospitalUpgradeV271;

// Original building transport; new upgrade admission follows the V263 native
// dialog. Historical construction remains delegated to its frozen adapter.
public sealed class HospitalUpgradeWire(VersionedProtocolAdapter protocol,ConstructionStore construction,HospitalUpgradeStore upgrades)
{
 private readonly ConstructionWire _construction=new(protocol,construction);
 private static (long Account,long Character) Owner(INativeGameStore? actor)
 {
  if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)throw new UnauthorizedAccessException("Authenticated native Hospital upgrade actor required");
  return(account,checked(actor.PlayerId-1_000_000));
 }
 private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
 public bool Handles(string? api)=>api is not null && _construction.Handles(api);
 public ConstructionDelivery Snapshot(INativeGameStore? actor,long after=0,bool all=false)=>_construction.Snapshot(actor,after,all);
 public byte[] Sync(ConstructionDelivery snapshot)=>_construction.Sync(snapshot);
 public HospitalUpgradeDelivery UpgradeSnapshot(INativeGameStore? actor,long after=0,bool all=false)
 {var owner=Owner(actor);return upgrades.Delivery(owner.Account,owner.Character,after,all);}
 public Dictionary<string,object?> Info(HospitalUpgradeJob job)=>new()
 {
  ["Id"]=job.Building,["Type"]=14,["Pos"]=new Dictionary<string,object?>{["X"]=job.X,["Y"]=job.Y},
  ["Level"]=job.State=="upgrading"?job.FromLevel:job.ToLevel,["State"]=job.State=="upgrading"?2:1,
  ["EndTime"]=job.State=="upgrading"?job.Due:0L,["CostTime"]=job.Duration
 };
 public byte[] UpgradeSync(HospitalUpgradeDelivery snapshot)=>snapshot.Jobs.Select(j=>protocol.Frame("ApiCompleteBuildingProgNtf",Info(j))).SelectMany(x=>x).ToArray();
 public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,out long? cursor)
 {
  cursor=null;var owner=Owner(actor);
  if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not {} fields)return Ack(request.ApiId,4);
  if(request.ApiName=="ApiUpgradeBuildingReq")
  {
   if(fields.GetValueOrDefault("Id") is not string id || fields.GetValueOrDefault("Seckill") is not bool instant || fields.TryGetValue("Discount",out var discount) && discount is not bool)return Ack(request.ApiId,4);
   var result=upgrades.Begin(owner.Account,owner.Character,id,instant,fields.GetValueOrDefault("Discount") is true);
   if(!result.Success || result.Job is null)return Ack(request.ApiId,8);
   var resources=((PostgresNativeGameStore)actor!).BuildingResources(owner.Character.ToString(System.Globalization.CultureInfo.InvariantCulture));
   return protocol.Frame("ApiUpgradeBuildingAck",Info(result.Job)).Concat(protocol.Frame("ApiResourceNtf",resources)).ToArray();
  }
  if(request.ApiName=="ApiNewBuildingReq" && fields.GetValueOrDefault("Type") is int newType &&
     newType==14 && UpgradeSnapshot(actor,0,true).Jobs.Length>0)
   // The legacy Hospital1 replay must not overwrite the native model of an
   // upgrading/completed Hospital2. Other types retain their own admissions.
   return Ack(request.ApiId,8);
  if(request.ApiName=="ApiCompleteBuildingProgReq")
  {
   if(fields.GetValueOrDefault("Id") is not string id)return Ack(request.ApiId,4);
   var job=UpgradeSnapshot(actor,0,true).Jobs.SingleOrDefault(j=>j.Building==id);
   if(job is not null)return Ack(request.ApiId,job.State=="completed"?1:8);
  }
  return _construction.Reply(request,actor,out cursor);
 }
 public byte[] PrepareBootstrap(byte[] bytes,INativeGameStore? actor)
 {
  var prepared=_construction.PrepareBootstrap(bytes,actor);if(actor is not PostgresNativeGameStore)return prepared;
  using var output=new MemoryStream();var offset=0;HospitalUpgradeDelivery? snapshot=null;
  while(offset<prepared.Length)
  {
   if(!protocol.TryDecodeFrame(prepared.AsSpan(offset),out var frame,out var consumed) || frame is null || consumed<=0)throw new InvalidDataException("Incomplete upgrade bootstrap response stream");
   var original=prepared.AsSpan(offset,consumed);var result=original.ToArray();
   if(frame.ApiName is "ApiBuildingListNtf" or "ApiGetBuildingListAck")
   {
    var fields=frame.Fields?.ToDictionary(p=>p.Key,p=>p.Value)??throw new InvalidDataException("Original bootstrap fields absent");
    if(!protocol.Frame(frame.ApiName,fields).AsSpan().SequenceEqual(original))throw new InvalidDataException("Original bootstrap cannot roundtrip exactly");
    if(fields.GetValueOrDefault("List") is not IEnumerable list)throw new InvalidDataException("Original building list absent");
    var entries=list.Cast<object?>().ToList();snapshot??=UpgradeSnapshot(actor,0,true);
    foreach(var job in snapshot.Jobs)
    {
     var matches=entries.Select((e,i)=>(Entry:e as Dictionary<string,object?>,Index:i)).Where(e=>e.Entry?.GetValueOrDefault("Id") as string==job.Building).ToArray();
     if(matches.Length!=1)throw new InvalidDataException("Exactly one existing persisted Hospital required");
     var existing=matches[0].Entry!;
     if(existing.GetValueOrDefault("Type") is not int type || type!=14 || existing.GetValueOrDefault("Pos") is not Dictionary<string,object?> pos || pos.GetValueOrDefault("X") is not int x || x!=job.X || pos.GetValueOrDefault("Y") is not int y || y!=job.Y)throw new InvalidDataException("Hospital upgrade identity differs from captured job");
     entries[matches[0].Index]=Info(job);
    }
    fields["List"]=entries.ToArray();result=protocol.Frame(frame.ApiName,fields);
   }
   output.Write(result);offset+=consumed;
  }
  return output.ToArray();
 }
}

public sealed class HospitalUpgradeSimulation(HospitalUpgradeStore store,ILogger<HospitalUpgradeSimulation> logger):BackgroundService
{
 protected override async Task ExecuteAsync(CancellationToken stoppingToken)
 {
  using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(100));
  try
  {
   do
   {
    try{var count=store.AdvanceDue(stoppingToken);if(count>0)logger.LogInformation("Durable original Hospital1->2 completed: {Count}",count);}
    catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
    catch(Exception error){logger.LogError("Hospital upgrade retained for retry: {ErrorType}",error.GetType().Name);}
   }while(await timer.WaitForNextTickAsync(stoppingToken));
  }
  catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
 }
}
