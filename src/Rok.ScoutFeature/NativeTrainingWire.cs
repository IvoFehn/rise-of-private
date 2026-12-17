using Rok.TrainingV105;

namespace Rok.TrainingWireV105;

public sealed class NativeTrainingWire
{
    private readonly VersionedProtocolAdapter protocol;
    private readonly TrainingStore store;
    private readonly NativeTrainingCancellationStore? cancellation;
    public NativeTrainingWire(VersionedProtocolAdapter protocol,TrainingStore store):this(protocol,store,null) { }
    public NativeTrainingWire(VersionedProtocolAdapter protocol,TrainingStore store,NativeTrainingCancellationStore? cancellation)
    {this.protocol=protocol;this.store=store;this.cancellation=cancellation;}
    private readonly Dictionary<string,int> _errors=OriginalErrors();
    private static Dictionary<string,int> OriginalErrors()
    {
        using var doc=System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(
            Environment.GetEnvironmentVariable("ROK_PROTOCOL_SCHEMA_PATH")??"./data/native-inventory/1.1.12.20/protocol-schema.json"));
        var root=doc.RootElement;
        if(root.GetProperty("clientVersion").GetString()!="1.1.12.20" ||
           root.GetProperty("sourceArchiveSha256").GetString()!="4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff")
            throw new InvalidDataException("Original training error descriptor source required.");
        var e=root.GetProperty("enums").GetProperty(".ErrorCode");
        var expected=new Dictionary<string,int>{{"OK",1},{"BadParam",4},{"ApiForbid",8},
            {"GsResNotEnough",110},{"GsTraingBeyondBuildingMax",145},{"GsTrainingNotOver",147},{"GsPromoteTroopCntLimit",169}};
        foreach(var item in expected)
            if(e.GetProperty(item.Key).GetInt32()!=item.Value)throw new InvalidDataException("Original training error enum drift.");
        return expected;
    }
    private int Error(string reason)=>reason switch
    {
        "invalid-training"=>_errors["BadParam"],
        "training-count-limit"=>_errors["GsTraingBeyondBuildingMax"],
        "insufficient-resources"=>_errors["GsResNotEnough"],
        "training-not-ready"=>_errors["GsTrainingNotOver"],
        "insufficient-units"=>_errors["GsPromoteTroopCntLimit"],
        _=>_errors["ApiForbid"]
    };
    private static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore || !long.TryParse(actor.AppUid,out var account) || account<=0 || actor.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated PostgreSQL actor required.");
        return(account,checked(actor.PlayerId-1_000_000));
    }
    // core-100: one log line per collected training/promotion job (303), set by the socket.
    public Action<string>? Log{get;set;}
    // 310 (promotion) exists only under the own local troop rules.
    public bool Handles(int api)=>api is 300 or 303 or 304 or 305 or 306 or 308 || api==310 && store.LocalPromotion;
    private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public TrainingSnapshot Snapshot(INativeGameStore? actor)
    {var owner=Owner(actor);return store.Snapshot(owner.Account,owner.Character);}
    public Dictionary<string,object?> Status(TrainingJob job)
    {
        var status=new Dictionary<string,object?>{["BuildingId"]=job.Building,["UnitId"]=job.Unit,["UnitCount"]=job.Count,
            ["LeftTime"]=Math.Max(0,job.Due-DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),["TotalTime"]=job.Total};
        if(LocalTroopRules.FromUnit(job) is { } from)status["FromUnitId"]=from;
        return status;
    }
    public byte[] Sync(TrainingSnapshot snapshot)
    {
        var (status,stock)=SyncParts(snapshot);
        return status.Concat(stock).ToArray();
    }
    // ApiTrainingStatusNtf, and ApiResourceNtf + ApiCastleDetailTroopNtf (balances and troop list).
    public (byte[] Status,byte[] Stock) SyncParts(TrainingSnapshot snapshot)
    {
        var (trainingAdd,trainingTimes)=snapshot.Character>0?LocalTrainingCapacity.Read(snapshot.Character):(0,0); // local-item-use-v2
        var status=protocol.Frame("ApiTrainingStatusNtf",new Dictionary<string,object?>{
            ["List"]=snapshot.Jobs.Select(Status).ToArray(),["TrainingAdd"]=trainingAdd,["TrainingTimes"]=trainingTimes});
        var res=new List<Dictionary<string,object?>>{
            new(){["Type"]=1,["Value"]=snapshot.Food},
            new(){["Type"]=2,["Value"]=snapshot.Wood}};
        if(snapshot.Stone is { } stone)res.Add(new(){["Type"]=3,["Value"]=stone});
        if(snapshot.Gold is { } gold)res.Add(new(){["Type"]=4,["Value"]=gold});
        var resource=protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=res.ToArray()});
        // Own rule local-hospital-v1: hospital wounded are Unit.BadHurt (client
        // HealingHandler.GetInjuredUnits); units with only wounded are listed with Count 0.
        var wounded=snapshot.Wounded??new Dictionary<int,long>();
        // core-100: one entry per unit (TrainingHandler.GetUnit returns the first UnitList match), stock sources summed.
        var merged=snapshot.UnitStocks.GroupBy(s=>s.Unit).Select(g=>new TrainingUnitStock(g.Key,g.Sum(s=>s.Count))).ToArray();
        var stocks=merged.Concat(wounded.Keys.Where(id=>merged.All(s=>s.Unit!=id)).Select(id=>new TrainingUnitStock(id,0))).ToArray();
        var units=protocol.Frame("ApiCastleDetailTroopNtf",new Dictionary<string,object?>{
            ["Units"]=stocks.Select(unit=>(object)new Dictionary<string,object?>{
                ["UnitId"]=unit.Unit,["Count"]=unit.Count,["MaxCount"]=unit.Count,["Hurt"]=0L,["BadHurt"]=wounded.GetValueOrDefault(unit.Unit)}).ToArray(),
            ["LowUnits"]=Array.Empty<object>(),["MaxLowUnitCapacity"]=0L,["ExtraBadHurt"]=Array.Empty<object>()});
        return(status,resource.Concat(units).ToArray());
    }
    public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor,out long? deliveredCursor)
    {
        if(!Handles(request.ApiId))throw new ArgumentException("Not a training request.");
        return Reply(request,Owner(actor),out deliveredCursor);
    }
    // Same reply for an already authenticated owner (component checks drive it without a gateway session).
    internal byte[] Reply(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner,out long? deliveredCursor)
    {
        deliveredCursor=null;
        if(!Handles(request.ApiId))throw new ArgumentException("Not a training request.");
        TrainingSnapshot Snapshot(object? _)=>store.Snapshot(owner.Account,owner.Character);
        object? actor=null;
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not { } fields)return Ack(request.ApiId,4);
        if(request.ApiId==305){var current=Snapshot(actor);deliveredCursor=current.Cursor;return Sync(current);}
        // These paths have no accepted original rules yet; no success or debit.
        if(request.ApiId is 304 or 308)return Ack(request.ApiId,8);
        if(request.ApiId==306)
        {
            if(store.LocalTroops && fields.Count==1 && fields.GetValueOrDefault("buildingId") is string localId &&
               store.CancelLocal(owner.Account,owner.Character,localId) is { } localCancel)
            {
                if(!localCancel.Success)return Ack(request.ApiId,Error(localCancel.Reason));
                var after=Snapshot(actor);deliveredCursor=after.Cursor;
                return Ack(request.ApiId,1).Concat(Sync(after)).ToArray();
            }
            if(cancellation is null)return Ack(request.ApiId,8);
            if(fields.Count!=1 || fields.GetValueOrDefault("buildingId") is not string cancelledId || string.IsNullOrEmpty(cancelledId) || cancelledId.Length>128)return Ack(request.ApiId,4);
            var cancelled=cancellation.Cancel(owner.Account,owner.Character,cancelledId);
            if(!cancelled.Success)return Ack(request.ApiId,Error(cancelled.Reason));
            var current=Snapshot(actor);deliveredCursor=current.Cursor;
            return Ack(request.ApiId,1).Concat(Sync(current)).ToArray();
        }
        if(request.ApiId==300)
        {
            if(fields.GetValueOrDefault("BuildingId") is not string building || fields.GetValueOrDefault("UnitId") is not int unit ||
               fields.GetValueOrDefault("UnitCount") is not long count || fields.GetValueOrDefault("Seckill") is not bool instant ||
               fields.TryGetValue("Discount",out var rawDiscount) && rawDiscount is not bool)return Ack(request.ApiId,4);
            var discount=fields.GetValueOrDefault("Discount") is true;
            var action=store.Begin(owner.Account,owner.Character,building,unit,count,instant,discount);
            if(!action.Success || action.Job is null)return Ack(request.ApiId,Error(action.Reason));
            var current=Snapshot(actor);deliveredCursor=current.Cursor;
            return protocol.Frame("ApiTrainingBeginAck",new Dictionary<string,object?>{["item"]=Status(action.Job)})
                .Concat(Sync(current)).ToArray();
        }
        if(request.ApiId==310)
        {
            if(fields.GetValueOrDefault("BuildingId") is not string building || fields.GetValueOrDefault("FromUnitId") is not int from ||
               fields.GetValueOrDefault("ToUnitId") is not int to || fields.GetValueOrDefault("UnitCount") is not long count ||
               fields.GetValueOrDefault("Seckill") is not bool instant ||
               fields.TryGetValue("Discount",out var rawDiscount) && rawDiscount is not bool)return Ack(request.ApiId,4);
            var promoted=store.Promote(owner.Account,owner.Character,building,from,to,count,instant,fields.GetValueOrDefault("Discount") is true);
            if(!promoted.Success || promoted.Job is null)return Ack(request.ApiId,Error(promoted.Reason));
            var current=Snapshot(actor);deliveredCursor=current.Cursor;
            // Client UIObjectTrainTroops closes the promotion panel in the 311 callback when
            // GetUnitCount(from)==0, so the troop list (1234) precedes the Ack; the status list
            // follows it (HandleTrainingStatusNtf rebuilds, as after 300).
            var (statusFrame,stockFrames)=SyncParts(current);
            return stockFrames.Concat(protocol.Frame("ApiPromoteBeginAck",new Dictionary<string,object?>{["item"]=Status(promoted.Job)}))
                .Concat(statusFrame).ToArray();
        }
        if(fields.GetValueOrDefault("buildingId") is not string id)return Ack(request.ApiId,4);
        var claim=store.Claim(owner.Account,owner.Character,id);
        if(!claim.Success)return Ack(request.ApiId,Error(claim.Reason));
        var claimed=Snapshot(actor);deliveredCursor=claimed.Cursor;
        // core-100 (client test core100-002: promoted T2 stayed 0 in the barracks window until re-login): a promotion claim sends
        // the troop list (1234) and resources BEFORE the CommAck, like the promotion start (310), and the status list after it.
        if(claim.Job is { } promotion && LocalTroopRules.FromUnit(promotion) is not null)
        {
            var (claimStatus,claimStock)=SyncParts(claimed);
            Log?.Invoke($"Promotion claimed: character {owner.Character}, building {id}, {promotion.Count} x unit {LocalTroopRules.FromUnit(promotion)} -> unit {promotion.Unit}{(claim.Replayed?" (replayed)":"")}");
            return claimStock.Concat(Ack(request.ApiId,1)).Concat(claimStatus).ToArray();
        }
        if(claim.Job is { } done)Log?.Invoke(LocalTroopRules.FromUnit(done) is int fromUnit
            ?$"Promotion claimed: character {owner.Character}, building {id}, {done.Count} x unit {fromUnit} -> unit {done.Unit}{(claim.Replayed?" (replayed)":"")}"
            :$"Training claimed: character {owner.Character}, building {id}, {done.Count} x unit {done.Unit}{(claim.Replayed?" (replayed)":"")}");
        return Ack(request.ApiId,1).Concat(Sync(claimed)).ToArray();
    }
}

public sealed class NativeTrainingSimulation(TrainingStore store,ILogger<NativeTrainingSimulation> logger):BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            do
            {
                try {var count=store.AdvanceDue(stoppingToken);if(count>0)logger.LogInformation("Durable native training ready: {Count}",count);}
                catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
                catch(Exception error){logger.LogError("Training advancement retained for retry: {ErrorType}",error.GetType().Name);}
            }while(await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){}
    }
}
