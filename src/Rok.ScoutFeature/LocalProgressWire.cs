using System.Globalization;

// Protocol side of local-achievements-v1 (API 9100-9113, AchievementHandler) and
// local-battle-pass-v1 (API 9801-9813, BattlePassHandler) for client 1.1.12.20.
// Requests without an Ack message are resolved through ApiCommAck{Api,Code}.
public sealed class LocalProgressWire(VersionedProtocolAdapter protocol,LocalProgressStore store)
{
    private static readonly HashSet<int> AchievementApis=[9101,9103,9105,9107,9109,9110,9112,9113];
    private static readonly HashSet<int> PassApis=[9802,9803,9804,9806,9807,9811,9812,9813];
    public LocalProgressStore Store=>store;
    public bool Handles(int api)=>store.Rules.Achievements is not null && AchievementApis.Contains(api) ||
        store.Rules.BattlePass is not null && PassApis.Contains(api) || store.MiniPassEnabled && MiniApis.Contains(api);
    // local-mini-pass-v1: 9852 level reward, 9853 mini task data, 9864 task trigger (QuestHandler, empty callback).
    private static readonly HashSet<int> MiniApis=[9852,9853,9864];
    // Claims that may pay resources/items: the socket streams item events first.
    public static bool IsClaim(int api)=>api is 9103 or 9112 or 9113 or 9802 or 9806 or 9852;

    // ---- Mini passes (local-mini-pass-v1) ------------------------------------------
    // ApiMiniTaskNtf (CommonBattlePassMgr -> BeginnerBattlePassHandler.NtfHandlerMiniTask): RewardStatus levels 1..15 contiguous,
    // FreeLoot always set, Time in ms, PayType 1 (free); no tasks (common_task_system_Quest has none for type 11).
    public byte[] MiniNtf(LocalMiniPassView v)=>protocol.Frame("ApiMiniTaskNtf",new Dictionary<string,object?>
    {
        ["Typ"]=v.Typ,["LevelInfo"]=new Dictionary<string,object?>{["Level"]=v.Level,["Exp"]=(int)v.LevelExp},["DailyStatus"]=0,["MaxLootLevel"]=0,
        ["RewardStatus"]=v.Levels.Select(l=>(object)Level(l)).ToArray(),
        ["Time"]=new Dictionary<string,object?>{["StartTime"]=v.StartMs,["EndTime"]=v.EndMs,["SeasonId"]=1,["Tags"]=Array.Empty<object>()},
        ["Tasks"]=Array.Empty<object>(),["Consts"]=Array.Empty<object>(),["PayType"]=LocalProgressStore.PayFree
    });
    public byte[] Ack(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    public sealed record Reply(byte[] Bytes,LocalProgressGrant? Grant=null);

    // ---- Achievements ------------------------------------------------------------

    public byte[] AchievementLogin(LocalAchievementView view)
    {
        return protocol.Frame("ApiAchievementLoginNtf",new Dictionary<string,object?>{
            ["CanClaim"]=store.Rules.Achievements!.CanClaimAtLogin && view.CanClaim(store.Catalog)?1:0,["NewAchievement"]=Array.Empty<object>()});
    }
    private static Dictionary<string,object?> Entry(LocalAchievementState a)=>new()
    {
        ["Id"]=a.Id,["CurrentParam"]=a.CurrentParam,["CompletedTime"]=a.CompletedMs,["OpenedReward"]=a.RewardClaimed
    };
    private static Dictionary<string,object?> Great(LocalGreatState g)=>new()
    {
        ["Id"]=g.Id,["CompletedSub"]=g.CompletedSubs.Cast<object>().ToArray(),["CompletedTime"]=g.CompletedMs
    };
    public byte[] AchievementList(LocalAchievementView view)=>protocol.Frame("ApiAchievementListAck",new Dictionary<string,object?>
    {
        ["List"]=view.List.Values.OrderBy(a=>a.Id).Select(a=>(object)Entry(a)).ToArray(),
        ["OpenedRewards"]=view.OpenedRewards.Cast<object>().ToArray(),["AchieveWall"]=view.Wall.Cast<object>().ToArray(),
        ["CompletedGreats"]=view.Greats.Select(g=>(object)Great(g)).ToArray(),
        ["OpenedGreats"]=view.Greats.Where(g=>g.Claimed).Select(g=>(object)g.Id).ToArray()
    });
    // Changed entries since the last frame sent on this connection (null = nothing new).
    public byte[]? AchievementUpdate(LocalAchievementView view,LocalAchievementView? sent)
    {
        var list=view.List.Values.Where(a=>sent?.List.GetValueOrDefault(a.Id) is not { } old || old.CurrentParam!=a.CurrentParam || old.CompletedMs!=a.CompletedMs || old.RewardClaimed!=a.RewardClaimed).ToArray();
        var greats=view.Greats.Where(g=>sent?.Greats.FirstOrDefault(x=>x.Id==g.Id) is not { } old || old.CompletedMs!=g.CompletedMs || old.CompletedSubs.Length!=g.CompletedSubs.Length).ToArray();
        if(list.Length==0 && greats.Length==0)return null;
        return protocol.Frame("ApiAchievementUpdateNtf",new Dictionary<string,object?>{
            ["List"]=list.Select(a=>(object)Entry(a)).ToArray(),["Greats"]=greats.Select(g=>(object)Great(g)).ToArray()});
    }

    // ---- Battle pass ---------------------------------------------------------------

    private static Dictionary<string,object?> Loot(LocalProgressLoot l)=>new(){["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value};
    // Wire GroupID of a week task is 0-based: BattlePassHandler proto 35/36 files it under m_aaMissionWeek[GroupID+1]
    // and the week tab counts as open only with tasks (UIObjectBattlePassMain proto 21). Sending the week number (1..5)
    // left week 1 empty ("locked, 00:00:00") and put week 5 outside WeekNum. Stored groups stay 1-based.
    public static int WireGroup(LocalPassTask t)=>t.TaskType==LocalProgressStore.TaskWeek?t.GroupId-1:t.GroupId;
    public static int StoreGroup(int taskType,int wireGroup)=>taskType==LocalProgressStore.TaskWeek?wireGroup+1:wireGroup;
    private static Dictionary<string,object?> Task(LocalPassTask t,bool paid)=>new()
    {
        ["TaskID"]=t.TaskId,["TaskStatus"]=t.Status,["GroupID"]=WireGroup(t),["TaskType"]=t.TaskType,["AddtionExp"]=paid,["RewardId"]=0,["ExtraRewardId"]=0
    };
    private static Dictionary<string,object?> Level(LocalPassLevel l)=>new()
    {
        ["Level"]=l.Level,["FreeGet"]=l.FreeGet,["PayGet"]=l.PayGet,
        ["FreeLoot"]=l.Free is null?new Dictionary<string,object?>{["Type"]=0,["SubType"]=0,["Value"]=0L}:Loot(l.Free),
        ["PayLoot"]=l.Pay.Select(p=>(object)Loot(p)).ToArray(),["IsFreeGrand"]=false,["IsPassGrand"]=false,["Loop"]=0,
        ["LoopFreeCnt"]=0,["LoopPayCnt"]=0,["FreeCondLocked"]=false,["PayCondLocked"]=Array.Empty<object>()
    };
    public byte[] PassNtf(LocalPassView v)
    {
        var paid=v.PayType>=LocalProgressStore.PayNormal && store.Rules.BattlePass!.PaidTaskBonus;
        return protocol.Frame("ApiBattlePassNtf",new Dictionary<string,object?>
        {
            ["RewardStatus"]=v.Levels.Select(l=>(object)Level(l)).ToArray(),
            ["LevelInfo"]=new Dictionary<string,object?>{["Level"]=v.Level,["Exp"]=(int)v.LevelExp},
            ["Time"]=new Dictionary<string,object?>{["StartTime"]=v.StartMs,["EndTime"]=v.EndMs,["SeasonId"]=v.SeasonId,["Tags"]=Array.Empty<object>()},
            ["Week"]=v.Week.Select(t=>(object)Task(t,paid)).ToArray(),["Season"]=v.Season.Select(t=>(object)Task(t,paid)).ToArray(),
            ["Consts"]=store.Catalog.PassConsts.OrderBy(p=>p.Key,StringComparer.Ordinal).Select(p=>(object)new Dictionary<string,object?>{["K"]=p.Key,["V"]=p.Value}).ToArray(),
            ["PayType"]=v.PayType,["DailyStatus"]=v.DailyStatus,["MaxLootLevel"]=0
        });
    }
    public byte[]? PassTaskUpdate(LocalPassView view,LocalPassView? sent)
    {
        var old=sent is null?new Dictionary<(int,int,int),long>():sent.Week.Concat(sent.Season).ToDictionary(t=>(t.TaskType,t.GroupId,t.TaskId),t=>t.Status);
        var changed=view.Week.Concat(view.Season).Where(t=>!old.TryGetValue((t.TaskType,t.GroupId,t.TaskId),out var s) || s!=t.Status).ToArray();
        if(changed.Length==0)return null;
        var paid=view.PayType>=LocalProgressStore.PayNormal && store.Rules.BattlePass!.PaidTaskBonus;
        return protocol.Frame("ApiBattlePassTaskListNtf",new Dictionary<string,object?>{["List"]=changed.Select(t=>(object)Task(t,paid)).ToArray()});
    }
    public byte[] Resources(LocalProgressGrant grant)=>grant.Resources.Length==0?[]:
        protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=grant.Resources.OrderBy(r=>r.Type)
            .Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});

    // ---- Requests ------------------------------------------------------------------

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character,bool itemsDeliverable)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        int I(string name)=>f.GetValueOrDefault(name) is { } v and not string?Convert.ToInt32(v,CultureInfo.InvariantCulture):0;
        byte[] Code(LocalProgressGrant g)=>Ack(frame.ApiId,g.Success?LocalProgressStore.Ok:g.Reason=="gems-not-enough"?LocalProgressStore.ResNotEnough:LocalProgressStore.Forbidden);
        switch(frame.ApiId)
        {
            case 9101:return new(AchievementList(store.Achievements(account,character)));
            case 9107:return new(protocol.Frame("ApiKingAchievementListAck",new Dictionary<string,object?>{["NoKingAchieve"]=true,["Completed"]=Array.Empty<object>()}));
            case 9105:
            {
                var player=Convert.ToInt64(f.GetValueOrDefault("PlayerId")??0L,CultureInfo.InvariantCulture);
                var data=player>1_000_000?store.PublicAchievements(player-1_000_000):null;
                return new(protocol.Frame("ApiPlayerAchievementListAck",new Dictionary<string,object?>{
                    ["AchieveWall"]=(data?.Wall??[]).Cast<object>().ToArray(),
                    ["AchieveTypeInfo"]=(data?.Types??[]).Select(t=>(object)new Dictionary<string,object?>{["K"]=(long)t.Type,["V"]=t.Count}).ToArray()}));
            }
            case 9109:
            case 9110:
            {
                var (code,wall)=store.ChangeWall(account,character,I("AchieveId"),frame.ApiId==9109);
                var ack=Ack(frame.ApiId,code);
                return new(code!=LocalProgressStore.Ok?ack:ack.Concat(protocol.Frame("ApiAchieveWallNtf",new Dictionary<string,object?>{["Achieves"]=wall.Cast<object>().ToArray()})).ToArray());
            }
            case 9103:{var g=store.ClaimAchievement(account,character,"score",I("RewardId"),itemsDeliverable);return new(Code(g),g);}
            case 9113:{var g=store.ClaimAchievement(account,character,"achieve",I("AchieveId"),itemsDeliverable);return new(Code(g),g);}
            case 9112:{var g=store.ClaimAchievement(account,character,"great",I("GreatAchieveId"),itemsDeliverable);return new(Code(g),g);}
            case 9803:
            {
                var view=store.BattlePass(account,character);
                // local-mini-pass-v1: 9803 is a loading step of the client (after its handlers are initialised): the Beginner pass
                // Ntf travels with it so BeginnerBattlePassHandler adds the event entry even if the login push was cleared.
                var mini=store.MiniPassEnabled?store.MiniPass(account,character):null;
                var miniBytes=mini is null?[]:MiniNtf(mini);
                return new(view is null?[..miniBytes,..Ack(9803,LocalProgressStore.Forbidden)]:[..PassNtf(view),..miniBytes,..Ack(9803,LocalProgressStore.Ok)]);
            }
            case 9812:
            {
                var view=store.BattlePass(account,character);
                return new(view is null?Ack(9812,LocalProgressStore.Forbidden):PassNtf(view));
            }
            case 9804:
            {
                var group=StoreGroup(I("TaskType"),I("GroupID"));
                var g=store.ClaimPassTask(account,character,I("TaskType"),I("TaskID"),group);
                if(!g.Success)return new(Code(g),g);
                var view=store.BattlePass(account,character)!;
                var task=view.Week.Concat(view.Season).Where(t=>t.TaskId==I("TaskID") && t.TaskType==I("TaskType") && (t.TaskType==LocalProgressStore.TaskSeason || t.GroupId==group)).ToArray();
                var paid=view.PayType>=LocalProgressStore.PayNormal && store.Rules.BattlePass!.PaidTaskBonus;
                return new(protocol.Frame("ApiBattlePassTaskListNtf",new Dictionary<string,object?>{["List"]=task.Select(t=>(object)Task(t,paid)).ToArray()})
                    .Concat(PassNtf(view)).Concat(Ack(9804,LocalProgressStore.Ok)).ToArray(),g);
            }
            case 9802:
            {
                var g=store.ClaimPassLevels(account,character,I("Level"),I("RewardType"),itemsDeliverable);
                if(!g.Success)return new(Code(g),g);
                var view=store.BattlePass(account,character)!;
                var levels=g.Keys.Select(k=>int.Parse(k[(k.LastIndexOf(':')+1)..],CultureInfo.InvariantCulture)).ToHashSet();
                return new(protocol.Frame("ApiBattlePassGetLevelRewardAck",new Dictionary<string,object?>{
                    ["RewardStatusList"]=view.Levels.Where(l=>levels.Contains(l.Level)).Select(l=>(object)Level(l)).ToArray()}),g);
            }
            case 9806:
            {
                var g=store.BuyPassLevels(account,character,I("level"));
                if(!g.Success)return new(Code(g),g);
                return new(PassNtf(store.BattlePass(account,character)!).Concat(Ack(9806,LocalProgressStore.Ok)).ToArray(),g);
            }
            case 9807:
            {
                var g=store.ClaimPassDaily(account,character);
                if(!g.Success)return new(Code(g),g);
                return new(PassNtf(store.BattlePass(account,character)!).Concat(Ack(9807,LocalProgressStore.Ok)).ToArray(),g);
            }
            // local-mini-pass-v1 (Beginner pass, Typ 11).
            case 9853:
            {
                var view=I("Typ")==LocalProgressStore.MiniBeginner?store.MiniPass(account,character):null;
                return new(view is null?Ack(9853,LocalProgressStore.Ok):MiniNtf(view).Concat(Ack(9853,LocalProgressStore.Ok)).ToArray());
            }
            case 9864:return new(Ack(9864,LocalProgressStore.Ok));
            case 9852:
            {
                var g=store.ClaimMiniLevels(account,character,I("Typ"),I("Level"),I("RewardType"),itemsDeliverable);
                if(!g.Success)return new(Code(g),g);
                var view=store.MiniPass(account,character)!;
                var levels=g.Keys.Select(k=>int.Parse(k[(k.LastIndexOf(':')+1)..],CultureInfo.InvariantCulture)).ToHashSet();
                return new(protocol.Frame("ApiMiniTaskGetLevelRewardAck",new Dictionary<string,object?>{["Typ"]=view.Typ,
                    ["RewardStatusList"]=view.Levels.Where(l=>levels.Contains(l.Level)).Select(l=>(object)Level(l)).ToArray()}),g);
            }
            case 9811:return new(Ack(9811,LocalProgressStore.Ok));
            case 9813:return new(Ack(9813,LocalProgressStore.Forbidden)); // Loop rewards beyond Top_level: not part of local-battle-pass-v1.
            default:throw new InvalidDataException("Progress API is not handled");
        }
    }
}
