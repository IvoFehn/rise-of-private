using System.Text.Json.Nodes;

// Wire of local-expedition-v1 (docs/local-rules/expedition.md) on local-instances-v1 (docs/local-rules/instances.md).
// Original client flow 1.1.12.20 (ScenarioHandler / ScenarioMgr / DungeonHandler / DungeonMgr bytecode):
//  UIObjectScenarioMapMainPage.OnChallengeClick -> ScenarioMgr.StartScenario -> 3020 StartScenarioReq{CfgID}
//  -> 3021 StartScenarioAck{Info=DungeonInfo, IsExistDungeon}; callback(session) -> ProcessScenarioDungeonUpdate:
//  state InitComplete -> EnterDungeonMap -> (session) 3015 GuestEnterDungeonMapReq -> 3016 Ack{WorldMap,TS,InitPos,DungeonId}
//  -> InitDungeonMapObjs, (session) 1004 UpdateViewReq -> CommAck OK, GetPrepareInfo -> (session) 3012 GetScenarioPrepareInfoReq
//  -> 3013 Ack{TargetCharId,SpawnPosList,...}; 3038 GetScenarioTroopReq{CfgID} -> 3039 Ack{Heros,Buff,Units,Troops};
//  StartCreateTroop (player picks commanders/units per spawn position) -> DoLandDungeonMap -> (session) 3010 LandDungeonMapReq
//  {Session,Troops} -> 3011 Ack{StartTime,EndTime} -> (session) 3008 EnterDungeonMapReq -> 3009 Ack -> STATE_RUNNING (HUD).
//  3007 DungeonUpdateNtf{State Success|Fail} -> after 2 s EndScenario -> 3022 EndScenarioReq -> 3023 Ack{FirstLoots,Loots,
//  FinishedStar[],Info,BattleState} -> ScenarioVictoryPage / EnvironmentDefeat -> ExitScenarioMode (client loads the city again).
//  HUD exit: EndScenario before a result (abort). 3026 GetScenarioRewardReq{CfgID,All} (3-star reward), shop 3028/3030/3032,
//  7603 BattleMenuReq -> 7604 BattleMenuNtf (+ CommAck) feeds the campaign menu (GVGEntranceHandler, id 1 = Scenario).
public sealed record LocalExpeditionReply(byte[] Head,long ItemEventId,byte[] Tail);

public sealed class LocalExpeditionRun(LocalExpeditionStage stage,long objectBase)
{
    public LocalExpeditionStage Stage {get;}=stage;
    public long ObjectBase {get;}=objectBase;
    public List<(int Pos,long CharId,int HeroId,int HeroLevel,int HeroStar,Dictionary<int,long> Units,(int HeroId,int Label)[] Heroes)> Landed {get;}=[];
    public LocalExpeditionBattle? Battle {get;set;}
    public bool Entered {get;set;}
    public long EnemyId(int index)=>ObjectBase+100+index;
}

public sealed class LocalExpeditionWire(VersionedProtocolAdapter protocol,LocalExpeditionStore store,LocalInstanceTransport transport,
    LocalInstanceRegistry instances,LocalCommanderStore? commanders)
{
    public const int GetScenarioInfoReq=3024,StartScenarioReq=3020,EndScenarioReq=3022,GetScenarioRewardReq=3026,GetScenarioShopReq=3028,
        RefreshScenarioShopReq=3030,BuyScenarioShopReq=3032,GetScenarioTroopReq=3038,GetScenarioPrepareInfoReq=3012,CastHeroRageSkillReq=3056,
        BattleMenuReq=7603;
    private static long _objects;
    // Requests answered by this wire (directly or inside the instance envelope 3005); inventory/idle-catalog marker.
    public static readonly string[] ApiNames=["ApiGetScenarioInfoReq","ApiStartScenarioReq","ApiEndScenarioReq","ApiGetScenarioRewardReq",
        "ApiGetScenarioShopReq","ApiRefreshScenarioShopReq","ApiBuyScenarioShopReq","ApiGetScenarioTroopReq","ApiGetScenarioPrepareInfoReq",
        "ApiCastHeroRageSkillReq","ApiBattleMenuReq","ApiGuestEnterDungeonMapReq","ApiEnterDungeonMapReq","ApiLandDungeonMapReq",
        "ApiExitDungeonMapReq","ApiDungeonMapReq"];
    public LocalExpeditionStore Store=>store;
    public static bool Handles(int api)=>api is GetScenarioInfoReq or StartScenarioReq or EndScenarioReq or GetScenarioRewardReq or GetScenarioShopReq
        or RefreshScenarioShopReq or BuyScenarioShopReq or GetScenarioTroopReq;
    public bool HandlesBattleMenu=>store.Rules.Settings.BattleMenu;
    private byte[] Frame(string api,Dictionary<string,object?> fields)=>protocol.Frame(api,fields);
    private byte[] Comm(int api,int code)=>transport.CommAck(api,code);
    private static object[] Loots(IEnumerable<LocalLoot> loots)=>loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray();
    private static Dictionary<string,object?> LootList(IEnumerable<LocalLoot> loots)=>new(){["Loots"]=Loots(loots)};
    private static Dictionary<string,object?> Info(int cfg,int star,int rewardStar)=>new(){["CfgID"]=cfg,["Star"]=star,["GetRewardStar"]=rewardStar};
    public byte[] EmblemNtf(long emblems)=>Frame("ApiResourceNtf",new(){["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=LocalExpeditionRules.Emblem,["Value"]=emblems}}});
    private byte[] ResourceNtf(LocalRewardResource[] resources)=>resources.Length==0?[]:Frame("ApiResourceNtf",new()
        {["Res"]=resources.Select(r=>(object)new Dictionary<string,object?>{["Type"]=r.Type,["Value"]=r.After}).ToArray()});
    private static int Int(VersionedProtocolAdapter.GatewayFrame f,string name)=>f.Fields?.GetValueOrDefault(name) switch{int i=>i,long l=>(int)l,_=>0};

    // Login: medal balance (CityBuildRssHandler.GetUserRss(Emblem)) and the end of any earlier instance of this character.
    public byte[] Login(long character)
    {
        instances.EndForMember(character,LocalInstanceMaps.TypeScenario);
        return EmblemNtf(store.Emblems(character));
    }

    public byte[] BattleMenu(long character)
    {
        var hall=store.HallLevel(character);
        var progress=store.Stages(character).Count(s=>s.Star>0);
        var battle=new List<object>
        {
            new Dictionary<string,object?>{["Id"]=1,["Unlock"]=hall>=store.Rules.UnlockHall?3:2,["Reason"]=1,["Order"]=2}
        };
        foreach(var extra in LocalBattleMenu.Entries(character,hall))battle.Add(extra);
        var fields=new Dictionary<string,object?>{["Battle"]=battle.ToArray(),["ScenarioProgress"]=progress};
        foreach(var (key,value) in LocalBattleMenu.Fields(character))fields[key]=value;
        return Frame("ApiBattleMenuNtf",fields)
            .Concat(Comm(BattleMenuReq,LocalInstanceMaps.CodeOk)).ToArray();
    }

    public LocalExpeditionReply Handle(VersionedProtocolAdapter.GatewayFrame request,long account,long character,
        IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroes=null)
    {
        switch(request.ApiId)
        {
            case GetScenarioInfoReq:
                return new(Frame("ApiGetScenarioInfoAck",new(){["List"]=store.Stages(character).Select(s=>(object)Info(s.CfgId,s.Star,s.RewardStar)).ToArray()}),0,[]);
            case StartScenarioReq: return new(Start(request,character),0,[]);
            case GetScenarioTroopReq: return new(Troops(account,character,heroes),0,[]);
            case EndScenarioReq: return End(account,character);
            case GetScenarioRewardReq:
            {
                var cfg=Int(request,"CfgID");var all=request.Fields?.GetValueOrDefault("All") is true;
                var claim=store.ClaimStarRewards(account,character,all?null:cfg);
                if(!claim.Success)return new(Comm(GetScenarioRewardReq,claim.Reason=="nothing-to-claim"?LocalInstanceMaps.Forbid:LocalInstanceMaps.Forbid),0,[]);
                return new(ResourceNtf(claim.Resources).Concat(EmblemNtf(claim.Emblems)).ToArray(),claim.ItemEventId,
                    Frame("ApiGetScenarioRewardAck",new(){["Loots"]=LootList(claim.Loots)}));
            }
            case GetScenarioShopReq: return new(Frame("ApiGetScenarioShopAck",Shop(character)),0,[]);
            case RefreshScenarioShopReq:
            {
                var r=store.Refresh(account,character);
                if(!r.Success)return new(Comm(RefreshScenarioShopReq,r.Code),0,[]);
                return new(ResourceNtf(r.Resources),0,Frame("ApiRefreshScenarioShopAck",Shop(character)));
            }
            case BuyScenarioShopReq:
            {
                var r=store.Buy(account,character,Int(request,"Id"));
                if(!r.Success)return new(Comm(BuyScenarioShopReq,r.Code),0,[]);
                return new(EmblemNtf(r.Emblems),r.ItemEventId,Comm(BuyScenarioShopReq,LocalInstanceMaps.CodeOk));
            }
        }
        throw new InvalidOperationException("Not an expedition request");
    }

    private Dictionary<string,object?> Shop(long character)
    {
        var s=store.Shop(character);
        return new()
        {
            ["RefreshTimes"]=s.Refreshes,["RefreshTimeMax"]=store.Rules.ShopRefreshMax,["RefreshCost"]=store.Rules.ShopRefreshCost,
            ["Items"]=s.Items.Select(i=>(object)new Dictionary<string,object?>{["Id"]=i.Item.Id,["ItemId"]=i.Item.ItemId,["Count"]=i.Item.Count,
                ["Price"]=i.Item.Price,["Limit"]=i.Item.DailyLimit>0,["Bought"]=i.Item.DailyLimit>0 && i.Bought>=i.Item.DailyLimit,
                ["LimitCount"]=(long)Math.Max(0,i.Item.DailyLimit-i.Bought)}).ToArray()
        };
    }

    private byte[] Start(VersionedProtocolAdapter.GatewayFrame request,long character)
    {
        var cfg=Int(request,"CfgID");
        if(!store.Rules.Stages.TryGetValue(cfg,out var stage))return Comm(StartScenarioReq,3050);
        if(!store.CanChallenge(character,stage,out var code))return Comm(StartScenarioReq,code);
        instances.EndForMember(character,LocalInstanceMaps.TypeScenario); // one expedition at a time; an older one is abandoned
        var instance=instances.Create(LocalInstanceMaps.TypeScenario,cfg,character);
        instance.State=LocalInstanceMaps.StateInitComplete;
        instance.Data=new LocalExpeditionRun(stage,9_000_000_000_000+Interlocked.Increment(ref _objects)*1000);
        return Frame("ApiStartScenarioAck",new(){["Info"]=transport.DungeonInfo(instance),["IsExistDungeon"]=false});
    }

    // The player's commanders as protocol HeroInfo fields. The connection passes the full hero list (retained documents merged
    // with the local-commanders overlay, the same list as ApiHeroListAck); without it only the overlay is known. Client-test
    // finding inst-003: the overlay alone lacks the starting commanders (e.g. Scipio), so 3010 was refused (CommAck 4) and the
    // client showed LC_COMMON_SCENARIO_TROOP_INVALID and ended the stage (ScenarioMgr DoLandDungeonMap failure branch).
    private IReadOnlyList<IReadOnlyDictionary<string,object?>>? HeroList(long account,long character,IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroes)
    {
        if(heroes is not null)return heroes;
        if(commanders is null)return null;
        try{return commanders.OverlayHeroes(account,character).Select(h=>(IReadOnlyDictionary<string,object?>)commanders.HeroFields(h)).ToArray();}
        catch(Exception error) when(error is InvalidDataException or UnauthorizedAccessException){return [];}
    }
    private static int HeroInt(IReadOnlyDictionary<string,object?> h,string key)=>h.GetValueOrDefault(key) switch{int i=>i,long l=>(int)l,_=>0};

    private byte[] Troops(long account,long character,IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroList)
    {
        var heroes=HeroList(account,character,heroList)?.Cast<object>().ToArray()??[];
        var pool=store.Pool(character);
        return Frame("ApiGetScenarioTroopAck",new()
        {
            ["Heros"]=heroes,["Buff"]=new Dictionary<string,object?>{["Nodes"]=Array.Empty<object>()},
            ["Units"]=pool.OrderBy(p=>p.Key).Select(p=>(object)new Dictionary<string,object?>{["UnitId"]=p.Key,["Count"]=p.Value}).ToArray(),
            ["Troops"]=Array.Empty<object>()
        });
    }

    // ---------------------------------------------------------------- instance map (session-wrapped requests)
    public bool Owns(LocalInstance instance)=>instance.Type==LocalInstanceMaps.TypeScenario && instance.Data is LocalExpeditionRun;

    // 3010 LandDungeonMapReq: ScenarioHandler.LandDungeonMapReq sends it WITHOUT the session envelope
    // (NetMessageMgr:SendRequest(api, msg, callback, ApiLandDungeonMapAck) - 4 arguments; the session is only the field
    // msg.Session). The plain 3011 ApiLandDungeonMapAck{StartTime,EndTime} lets the callback store the times and send the
    // session-wrapped 3008 EnterDungeonMapReq; on a CommAck error the client calls the failure callback and leaves the stage.
    public byte[] LandDirect(VersionedProtocolAdapter.GatewayFrame request,long account,long character,
        IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroes=null,Action<string>? log=null)
    {
        var session=request.Fields?.GetValueOrDefault("Session") as string;
        var instance=session is null?null:instances.Get(session);
        if(instance is null)return Comm(LocalInstanceMaps.LandDungeonMapReq,LocalInstanceMaps.DungeonNotFound);
        if(!instance.Members.Contains(character) || !Owns(instance))return Comm(LocalInstanceMaps.LandDungeonMapReq,LocalInstanceMaps.NotInThisDungeon);
        lock(instance.Gate)return Land(instance,(LocalExpeditionRun)instance.Data!,request,account,character,heroes,log);
    }
    // Framed replies (caller wraps them into 3006 with the session).
    public byte[] Nested(LocalInstance instance,VersionedProtocolAdapter.GatewayFrame inner,long account,long character,Action<string>? log=null,
        IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroes=null)
    {
        var run=(LocalExpeditionRun)instance.Data!;
        lock(instance.Gate)
        switch(inner.ApiId)
        {
            case LocalInstanceMaps.GuestEnterDungeonMapReq:
                return Frame("ApiGuestEnterDungeonMapAck",EnterFields(instance,run,character,false));
            case LocalInstanceMaps.EnterDungeonMapReq:
            {
                var reply=Frame("ApiEnterDungeonMapAck",EnterFields(instance,run,character,run.Battle is not null));
                if(run.Battle is not null && !run.Entered)
                {
                    run.Entered=true;ScheduleResult(instance,run,character,log);
                    // DungeonHandler.EnterDungeonMapReq (land path) only stores the ack; the landed troops appear through
                    // SquareUpdateNtf of the session (WorldMapHandler.HandleSquareUpdateNtf), sent right after the ack.
                    var tick=LocalInstanceTransport.Tick(instance);
                    reply=reply.Concat(run.Landed.SelectMany(l=>Frame("ApiSquareUpdateNtf",new(){["Square"]=PlayerSquare(run,l,character,false),["Tick"]=tick}))).ToArray();
                }
                return reply;
            }
            case LocalInstanceMaps.UpdateViewReq:return Comm(LocalInstanceMaps.UpdateViewReq,LocalInstanceMaps.CodeOk);
            case GetScenarioPrepareInfoReq:return Frame("ApiGetScenarioPrepareInfoAck",Prepare(run));
            case LocalInstanceMaps.LandDungeonMapReq:return Land(instance,run,inner,account,character,heroes,log);
            case CastHeroRageSkillReq:return Comm(CastHeroRageSkillReq,LocalInstanceMaps.CodeOk);
            default:
                // Own rule: other commands inside the expedition map (moving/attacking with the landed troops) are accepted
                // without effect; the battle is resolved by the server (local-expedition-v1 auto-resolve).
                return Comm(inner.ApiId,LocalInstanceMaps.CodeOk);
        }
    }

    private Dictionary<string,object?> EnterFields(LocalInstance instance,LocalExpeditionRun run,long character,bool withPlayer)
    {
        var tick=LocalInstanceTransport.Tick(instance);
        var squares=run.Stage.Enemies.Select(e=>(object)EnemySquare(run,e,tick)).ToList();
        if(withPlayer)squares.AddRange(run.Landed.Select(l=>(object)PlayerSquare(run,l,character,false)));
        var init=LocalExpeditionRules.InitPos;
        return new()
        {
            ["WorldMap"]=transport.WorldMap(run.Stage.Map,tick,squares),["TS"]=LocalInstanceMaps.NowMs,
            ["InitPos"]=LocalInstanceTransport.Pos(init.X,init.Y),["DungeonId"]=run.Stage.Id
        };
    }

    private Dictionary<string,object?> Prepare(LocalExpeditionRun run)
    {
        var spawns=LocalExpeditionRules.PlayerSpawns.Take(Math.Max(1,run.Stage.TroopsLimit)).Select((p,i)=>(object)new Dictionary<string,object?>
        {
            ["Id"]=i+1,["Pos"]=LocalInstanceTransport.Pos(p.X,p.Y),["Dir"]=LocalInstanceTransport.Pos(1,0.5),["Type"]=3 // SimpleTroopType PlyTroop
        }).ToArray();
        var f=new Dictionary<string,object?>{["SpawnPosList"]=spawns,["CameraInitPoints"]=Array.Empty<object>(),["GuideTargetPoints"]=Array.Empty<object>()};
        if(run.Stage.BossIndex>0)f["TargetCharId"]=run.EnemyId(run.Stage.BossIndex);
        return f;
    }

    private byte[] Land(LocalInstance instance,LocalExpeditionRun run,VersionedProtocolAdapter.GatewayFrame inner,long account,long character,
        IReadOnlyList<IReadOnlyDictionary<string,object?>>? heroList=null,Action<string>? log=null)
    {
        byte[] Refuse(int code,string why){log?.Invoke($"Expedition land refused: code {code} ({why})");return Comm(LocalInstanceMaps.LandDungeonMapReq,code);}
        if(run.Battle is not null)return Frame("ApiLandDungeonMapAck",new(){["StartTime"]=instance.StartMs,["EndTime"]=instance.EndMs});
        if(inner.Fields?.GetValueOrDefault("Session") as string!=instance.Session)return Refuse(LocalInstanceMaps.NotInThisDungeon,"session");
        var troops=(inner.Fields?.GetValueOrDefault("Troops") as IEnumerable<object?>)?.OfType<IReadOnlyDictionary<string,object?>>().ToArray()??[];
        if(troops.Length==0 || troops.Length>run.Stage.TroopsLimit)return Refuse(3008,"troop count "+troops.Length); // DMDungeonLandPosErr
        var pool=store.Pool(character);var used=new Dictionary<int,long>();
        // Ownership is enforced only against the full hero list of the connection (retained + overlay); the overlay alone
        // (no hero progression) only supplies levels/stars.
        var known=HeroList(account,character,heroList);
        var owned=new Dictionary<int,IReadOnlyDictionary<string,object?>>();
        foreach(var h in known??[])if(HeroInt(h,"HeroId") is >0 and var id)owned[id]=h;
        var heroesUsed=new HashSet<int>();var landed=new List<(int,long,int,int,int,Dictionary<int,long>,(int,int)[])>();
        foreach(var t in troops)
        {
            var pos=t.GetValueOrDefault("Id") switch{int i=>i,long l=>(int)l,_=>0};
            if(pos<1 || pos>LocalExpeditionRules.PlayerSpawns.Length || landed.Any(x=>x.Item1==pos))return Refuse(3008,"spawn position "+pos);
            var heroes=(t.GetValueOrDefault("Heros") as IEnumerable<object?>)?.OfType<IReadOnlyDictionary<string,object?>>()
                .Select(h=>(HeroId:h.GetValueOrDefault("HeroId") is int hid?hid:0,Label:h.GetValueOrDefault("Label") is int lb?lb:1)).ToArray()??[];
            if(heroes.Length==0 || heroes.Any(h=>h.HeroId<=0 || !heroesUsed.Add(h.HeroId) || heroList is not null && !owned.ContainsKey(h.HeroId)))
                return Refuse(LocalInstanceMaps.BadParam,"commanders "+string.Join(",",heroes.Select(h=>h.HeroId))+" of "+(heroList?.Count.ToString()??"unchecked")+" known");
            var units=new Dictionary<int,long>();
            foreach(var u in (t.GetValueOrDefault("Units") as IEnumerable<object?>)?.OfType<IReadOnlyDictionary<string,object?>>()??[])
            {
                var id=u.GetValueOrDefault("UnitId") is int uid?uid:0;var count=u.GetValueOrDefault("Count") switch{long c=>c,int c=>c,_=>0L};
                if(id<=0 || count<=0)continue;
                units[id]=units.GetValueOrDefault(id)+count;used[id]=used.GetValueOrDefault(id)+count;
            }
            if(units.Count==0)return Refuse(LocalInstanceMaps.BadParam,"no units");
            var main=heroes.FirstOrDefault(h=>h.Label==1);if(main.HeroId==0)main=heroes[0];
            var level=owned.TryGetValue(main.HeroId,out var mh)?Math.Max(1,HeroInt(mh,"Level")):1;
            var star=owned.TryGetValue(main.HeroId,out var sh)?Math.Max(1,HeroInt(sh,"Star")):1;
            landed.Add((pos,run.ObjectBase+pos,main.HeroId,level,star,units,heroes.Select(h=>(h.HeroId,h.Label)).ToArray()));
        }
        if(used.Any(u=>u.Value>pool.GetValueOrDefault(u.Key)))
            return Refuse(LocalRewardGranter.ResNotEnough,"units "+string.Join(",",used.Select(u=>$"{u.Key}:{u.Value}/{pool.GetValueOrDefault(u.Key)}")));
        run.Landed.AddRange(landed);
        var heroLevel=landed.Max(l=>l.Item4);
        run.Battle=store.Rules.Battle(run.Stage,used,heroLevel);
        instance.State=LocalInstanceMaps.StateRunning;
        instance.StartMs=LocalInstanceMaps.NowMs;instance.EndMs=instance.StartMs+run.Stage.GameTime*1000L;
        return Frame("ApiLandDungeonMapAck",new(){["StartTime"]=instance.StartMs,["EndTime"]=instance.EndMs});
    }

    // Result push (own rule): fighting marks after 1 s, the losing side disappears and DungeonUpdateNtf Success/Fail
    // follows resultDelaySeconds after the client entered the running map.
    private void ScheduleResult(LocalInstance instance,LocalExpeditionRun run,long character,Action<string>? log)
    {
        var delay=TimeSpan.FromSeconds(store.Rules.Settings.ResultDelaySeconds);
        LocalInstanceTimers.After(instance,TimeSpan.FromSeconds(1),async()=>
        {
            byte[] frames;
            lock(instance.Gate)
            {
                var tick=LocalInstanceTransport.Tick(instance);
                frames=run.Stage.Enemies.Select(e=>Frame("ApiSquareUpdateNtf",new(){["Square"]=EnemySquare(run,e,tick,true),["Tick"]=tick}))
                    .Concat(run.Landed.Select(l=>Frame("ApiSquareUpdateNtf",new(){["Square"]=PlayerSquare(run,l,character,true),["Tick"]=tick}))).SelectMany(b=>b).ToArray();
            }
            await LocalInstanceTimers.Send(character,transport.Wrap(instance.Session,frames));
        },e=>log?.Invoke("Expedition fight push failed: "+e.GetType().Name));
        LocalInstanceTimers.After(instance,delay,async()=>
        {
            byte[] bytes;
            lock(instance.Gate)
            {
                if(instance.Finished || run.Battle is null)return;
                var win=run.Battle.Win;
                instance.State=win?LocalInstanceMaps.StateSuccess:LocalInstanceMaps.StateFail;
                instance.FailReason=win?LocalInstanceMaps.FailNone:run.Battle.Seconds>=run.Stage.GameTime?LocalInstanceMaps.FailTimeout:LocalInstanceMaps.FailKilled;
                var tick=LocalInstanceTransport.Tick(instance);
                var gone=win?run.Stage.Enemies.Select(e=>run.EnemyId(e.Index)):run.Landed.Select(l=>l.CharId);
                var disappear=gone.Select(id=>Frame("ApiCharDisappearNtf",new(){["CharId"]=id,["Tick"]=tick,["Dead"]=true,["DeadAnima"]=true})).SelectMany(b=>b).ToArray();
                bytes=transport.Wrap(instance.Session,disappear).Concat(transport.DungeonUpdate(instance)).ToArray();
            }
            await LocalInstanceTimers.Send(character,bytes);
            log?.Invoke($"Expedition result pushed: stage {run.Stage.Id} {(run.Battle!.Win?"win":"defeat")} stars {run.Battle.FinishedStars.Length}");
        },e=>log?.Invoke("Expedition result push failed: "+e.GetType().Name));
    }

    private LocalExpeditionReply End(long account,long character)
    {
        var instance=instances.OfMember(character,LocalInstanceMaps.TypeScenario);
        if(instance?.Data is not LocalExpeditionRun run)return new(Comm(EndScenarioReq,LocalInstanceMaps.NoRunningDungeon),0,[]);
        LocalExpeditionBattle? battle;bool finished;
        lock(instance.Gate){battle=run.Battle;finished=instance.State is LocalInstanceMaps.StateSuccess or LocalInstanceMaps.StateFail;}
        instances.Remove(instance);
        var stage=run.Stage;
        if(!finished || battle is null)
        {
            // Abort before a result (HUD exit, error path): no rewards, no stars (own rule).
            var s=store.Stage(character,stage.Id);
            return new(Frame("ApiEndScenarioAck",new(){["FirstLoots"]=LootList([]),["Loots"]=LootList([]),["FinishedStar"]=Array.Empty<object>(),
                ["Info"]=Info(stage.Id,s?.Star??0,s?.RewardStar??0),["BattleState"]=Array.Empty<object>()}),0,[]);
        }
        var r=store.Finish(account,character,stage,battle,instance.Session);
        var state=run.Landed.Select(l=>(object)new Dictionary<string,object?>
        {
            ["PlayerId"]=LocalInstanceMaps.PlayerId(character),["TroopId"]=l.CharId,
            ["HurtTotal"]=battle.EnemyStart<=0?0L:battle.EnemyLost*l.Units.Values.Sum()/Math.Max(1,battle.PlayerStart),
            ["KillTotal"]=battle.EnemyLost*l.Units.Values.Sum()/Math.Max(1,battle.PlayerStart),
            ["Heros"]=l.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Label"]=h.Label}).ToArray(),
            ["MaxCnt"]=l.Units.Values.Sum()
        }).ToArray();
        var ack=Frame("ApiEndScenarioAck",new()
        {
            ["FirstLoots"]=LootList(r.FirstLoots),["Loots"]=LootList(r.Loots),
            ["FinishedStar"]=battle.Win?battle.FinishedStars.Select(s=>(object)s).ToArray():Array.Empty<object>(),
            ["Info"]=Info(stage.Id,r.Star,r.RewardStar),["BattleState"]=state
        });
        return new(ResourceNtf(r.Resources).Concat(r.FirstLoots.Any(l=>l.Type==1 && l.SubType==LocalExpeditionRules.Emblem)?EmblemNtf(r.Emblems):[]).ToArray(),r.ItemEventId,ack);
    }

    // ---------------------------------------------------------------- squares (barbarian/march templates of the world map)
    private Dictionary<string,object?> EnemySquare(LocalExpeditionRun run,LocalExpeditionEnemy e,int tick,bool fighting=false)
    {
        var id=run.EnemyId(e.Index);
        var spawn=LocalExpeditionRules.EnemySpawns[(e.Index-1)%LocalExpeditionRules.EnemySpawns.Length];
        var hero=new Dictionary<string,object?>{["HeroId"]=e.HeroId,["Level"]=e.HeroLevel,["Star"]=e.HeroStar,["Label"]=1,["Awaked"]=false,["Skills"]=Array.Empty<object>()};
        var units=e.Units.OrderBy(u=>u.Key).ToArray();
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=id,["Type"]=1,["Pos"]=LocalInstanceTransport.Pos(spawn.X,spawn.Y),["Radius"]=1f,["Dir"]=LocalInstanceTransport.Pos(-1,-0.5),["AllianceId"]=0L},
            ["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["Name"]="",["State"]=1,["IsFighting"]=fighting,["TownCenterLevel"]=0,
            // NpcType: the ordinary barbarian row of the commander level (client GetNpcConfig asserts a known type).
            ["NpcInfo"]=new Dictionary<string,object?>{["NpcType"]=Math.Clamp(e.HeroLevel,1,40),["DisappearTick"]=tick+86_400,["BType"]=LocalCombatRules.NpcBar},
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",["TroopId"]=id,["Heros"]=new object[]{hero},
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{new Dictionary<string,object?>
            {
                ["TroopId"]=id,["PlayerId"]=(long)LocalCombatRules.NpcPlayer,["PlayerName"]="",
                ["Heros"]=new object[]{new Dictionary<string,object?>{["HeroId"]=e.HeroId,["Label"]=1,["Level"]=e.HeroLevel,["Star"]=e.HeroStar,["Awaked"]=false}},
                ["HeroLevel"]=e.HeroLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                ["Units"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=u.Value,["MaxCount"]=u.Value}).ToArray(),
                ["SUnits"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=(int)Math.Min(int.MaxValue,u.Value),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Value)}).ToArray()
            }}
        };
    }
    private Dictionary<string,object?> PlayerSquare(LocalExpeditionRun run,(int Pos,long CharId,int HeroId,int HeroLevel,int HeroStar,Dictionary<int,long> Units,(int HeroId,int Label)[] Heroes) l,
        long character,bool fighting)
    {
        var playerId=LocalInstanceMaps.PlayerId(character);
        var spawn=LocalExpeditionRules.PlayerSpawns[(l.Pos-1)%LocalExpeditionRules.PlayerSpawns.Length];
        var heroes=l.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Level"]=h.HeroId==l.HeroId?l.HeroLevel:1,
            ["Star"]=h.HeroId==l.HeroId?l.HeroStar:1,["Label"]=h.Label,["Awaked"]=false,["Skills"]=Array.Empty<object>()}).ToArray();
        var units=l.Units.OrderBy(u=>u.Key).ToArray();
        return new()
        {
            ["Char"]=new Dictionary<string,object?>{["Id"]=l.CharId,["Type"]=1,["Pos"]=LocalInstanceTransport.Pos(spawn.X,spawn.Y),["Radius"]=1f,["Dir"]=LocalInstanceTransport.Pos(1,0.5),["AllianceId"]=0L},
            ["PlayerId"]=playerId,["Name"]="",["State"]=3,["IsFighting"]=fighting,["TownCenterLevel"]=store.HallLevel(character),
            ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=playerId,["PlayerName"]="",["TroopId"]=l.CharId,["Heros"]=heroes,
                ["Rage"]=new Dictionary<string,object?>{["Cur"]=0L,["Max"]=1000L},["SkillSystem"]=new Dictionary<string,object?>()},
            ["Troops"]=new object[]{new Dictionary<string,object?>
            {
                ["TroopId"]=l.CharId,["PlayerId"]=playerId,["PlayerName"]="",
                ["Heros"]=l.Heroes.Select(h=>(object)new Dictionary<string,object?>{["HeroId"]=h.HeroId,["Label"]=h.Label,["Level"]=h.HeroId==l.HeroId?l.HeroLevel:1,
                    ["Star"]=h.HeroId==l.HeroId?l.HeroStar:1,["Awaked"]=false}).ToArray(),
                ["HeroLevel"]=l.HeroLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                ["Units"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=u.Value,["MaxCount"]=u.Value}).ToArray(),
                ["SUnits"]=units.Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=(int)Math.Min(int.MaxValue,u.Value),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Value)}).ToArray()
            }},
            ["CaptainCastlePos"]=LocalInstanceTransport.Pos(spawn.X,spawn.Y)
        };
    }
}

// Campaign menu entries of other instance modes (GVGEntranceHandler.HandleGetBattleMenuNtf); each mode adds its own.
public static class LocalBattleMenu
{
    private static readonly List<Func<long,int,Dictionary<string,object?>?>> _entries=[];
    private static readonly List<Func<long,Dictionary<string,object?>>> _fields=[];
    public static void Register(Func<long,int,Dictionary<string,object?>?> entry){lock(_entries)_entries.Add(entry);}
    // Extra top-level ApiBattleMenuNtf fields of a mode (e.g. ArenaTimes/ArenaMaxTimes).
    public static void RegisterFields(Func<long,Dictionary<string,object?>> fields){lock(_entries)_fields.Add(fields);}
    public static IEnumerable<KeyValuePair<string,object?>> Fields(long character)
    {
        Func<long,Dictionary<string,object?>>[] list;lock(_entries)list=_fields.ToArray();
        foreach(var f in list)foreach(var kv in f(character))yield return kv;
    }
    public static IEnumerable<Dictionary<string,object?>> Entries(long character,int hall)
    {
        Func<long,int,Dictionary<string,object?>?>[] list;lock(_entries)list=_entries.ToArray();
        foreach(var e in list)if(e(character,hall) is { } d)yield return d;
    }
}
