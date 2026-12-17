// Own rule local-quests-v1: original quest protocol 140/141/142/143/144/145
// (QuestHandler: QuestListReq, HandleQuestListNtf, HandleQuestUpdateNtf, GetReward,
// GetChestReward, HandleQuestScoreNtf). One instance per gateway connection; it
// remembers the last delivered snapshot to push only real progress changes.
public sealed class LocalQuestWire(VersionedProtocolAdapter protocol,LocalQuestStore store)
{
    public sealed record Reply(NativeQuestWireReplyV404 Wire,bool TroopsChanged);
    private Dictionary<string,LocalQuestView>? _last;
    private string? _shape;
    public bool Listed=>_last is not null;
    public int PushIntervalMs=>store.Rules.Settings.ProgressPushMs;

    public static bool Handles(string? api)=>api is "ApiQuestListReq" or "ApiQuestGetRewardReq" or "ApiQuestChestRewardReq";

    public static (long Account,long Character) Owner(INativeGameStore? actor)
    {
        if(actor is not PostgresNativeGameStore pg || !long.TryParse(pg.AppUid,out var account) || account<=0 || pg.PlayerId<=1_000_000)
            throw new UnauthorizedAccessException("Authenticated quest actor required");
        return(account,checked(pg.PlayerId-1_000_000));
    }
    private byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static Dictionary<string,object?> Quest(LocalQuestView q)=>new()
    {["Id"]=q.Id,["Type"]=(int)q.Kind,["Stat"]=q.Stat,["CurrentParam"]=q.CurrentParam};

    public byte[] List(LocalQuestSnapshot s)
    {
        var fields=new Dictionary<string,object?>
        {
            ["DailyQuests"]=s.Daily.Select(q=>(object)Quest(q)).ToArray(),
            ["NormalQuests"]=s.Normal.Select(q=>(object)Quest(q)).ToArray(),
            ["CompletedQuests"]=s.Completed,
            ["Chests"]=s.Chests.Select(c=>(object)new Dictionary<string,object?>{["ChestId"]=c.Id,["Completed"]=c.Claimed}).ToArray(),
            ["QuestScores"]=s.Score,
            ["NextRefreshTs"]=s.NextRefreshMs,
            ["UseNext2"]=false,
            ["StrategicAchievedQuests"]=s.StrategicAchieved.Select(q=>(object)Quest(q)).ToArray(),
            ["QuestSchema"]=0,
            ["StrategicSchema"]=0
        };
        if(s.Strategic is { } main)fields["StrategicQuests"]=Quest(main);
        Remember(s);
        return protocol.Frame("ApiQuestListNtf",fields);
    }

    private static IEnumerable<LocalQuestView> Views(LocalQuestSnapshot s)=>
        (s.Strategic is null?Array.Empty<LocalQuestView>():new[]{s.Strategic}).Concat(s.Normal).Concat(s.Daily);
    private static string Shape(LocalQuestSnapshot s)=>string.Join('|',s.Day,s.Hall,s.Score,s.Strategic?.Id??0,
        string.Join(',',s.Normal.Select(q=>q.Id)),string.Join(',',s.Daily.Select(q=>q.Id)),string.Join(',',s.Completed),
        string.Join(',',s.Chests.Select(c=>c.Id+(c.Claimed?"c":""))),string.Join(',',s.StrategicAchieved.Select(q=>q.Id)));
    private void Remember(LocalQuestSnapshot s)
    {
        _last=Views(s).ToDictionary(q=>(int)q.Kind+":"+q.Id);_shape=Shape(s);
    }

    // Periodic push: a changed quest set gets a full list, changed progress an update.
    public byte[]? Progress((long Account,long Character) owner)
    {
        if(_last is null)return null;
        var s=store.Read(owner.Account,owner.Character);
        if(Shape(s)!=_shape)return List(s);
        var changed=Views(s).Where(q=>!_last.TryGetValue((int)q.Kind+":"+q.Id,out var old) || old!=q).ToArray();
        if(changed.Length==0)return null;
        Remember(s);
        return protocol.Frame("ApiQuestUpdateNtf",new Dictionary<string,object?>{["Quests"]=changed.Select(q=>(object)Quest(q)).ToArray()});
    }

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame request,INativeGameStore? actor)=>Handle(request,Owner(actor));

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame request,(long Account,long Character) owner)
    {
        var api=request.ApiId;
        if(!request.PayloadFullyKnown || request.PayloadHasDuplicateScalars || request.Fields is not { } f)
            return new(new(Ack(api,4),0),false);
        if(request.ApiName=="ApiQuestListReq")
            return new(new(f.Count==0?Ack(api,1).Concat(List(store.Read(owner.Account,owner.Character))).ToArray():Ack(api,4),0),false);
        var field=request.ApiName=="ApiQuestChestRewardReq"?"ChestId":"Id";
        if(f.Count!=1 || f.GetValueOrDefault(field) is not int id || id<=0)return new(new(Ack(api,4),0),false);
        var claim=request.ApiName=="ApiQuestChestRewardReq"
            ?store.ClaimChest(owner.Account,owner.Character,id)
            :store.Claim(owner.Account,owner.Character,id);
        var list=List(store.Read(owner.Account,owner.Character));
        if(!claim.Applied)return new(new(Ack(api,8).Concat(list).ToArray(),0),false);
        using var output=new MemoryStream();
        if(claim.ResourcesChanged)
            output.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>
            {["Res"]=claim.Wallet.OrderBy(x=>x.Key).Select(x=>(object)new Dictionary<string,object?>{["Type"]=x.Key,["Value"]=x.Value}).ToArray()}));
        if(claim.Kind!=LocalQuestKind.Chest)
        {
            var update=new Dictionary<string,object?>{["Quests"]=new object[]{Quest(new(claim.Kind,claim.Id,3,claim.CurrentParam))}};
            if(claim.NextStrategic is { } next)update["StrategicQuest"]=Quest(next);
            output.Write(protocol.Frame("ApiQuestUpdateNtf",update));
        }
        if(claim.ScoreChange>0)
            output.Write(protocol.Frame("ApiQuestScoresNtf",new Dictionary<string,object?>{["Scores"]=claim.ScoreAfter,["Changes"]=claim.ScoreChange}));
        output.Write(list);output.Write(Ack(api,1));
        return new(new(output.ToArray(),claim.ItemEventId),claim.TroopsChanged);
    }
}
