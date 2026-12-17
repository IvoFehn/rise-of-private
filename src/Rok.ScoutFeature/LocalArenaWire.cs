using System.Globalization;
using System.Text.Json.Nodes;

// Protocol side of local-arena-v1 (docs/local-rules/sunset-canyon.md), client 1.1.12.20 (AsyncPVPHandler.ls, AsyncPVPMgr.ls,
// UIObjectAsyncPVP*.ls, GVGEntranceHandler.ls, UIObjectGVGEntranceNew.ls, EvolutionHandler.ls, NetCallbacks.ls protos 256/257):
//  - Entrance: battle menu (GVGEntranceNew) row battlemenu_unlock Id 2 from ApiBattleMenuNtf 7604 (answer to 7603, then
//    CommAck); its click runs AsyncPVPMgr.OpenArenaCondition (proto 18): AsyncPVPData.OtherInfo (= ApiArenaTicketNtf 9605,
//    pushed at login) must exist and not Forbid, City Hall >= 10 and EvolutionHandler.IsTaskFinished(105) (kingdom milestone
//    "Sunset Canyon", ApiKingdomEvolutionNtf 3034 answering 3033 at login; otherwise "Unlocked after completing chapter ...").
//    Then ReqRankInfo 9606 -> ApiArenaRankListAck; handler 4/0 ignores it unless IdPosList has exactly 16 entries.
//  - ArenaTicketInfo: DailyTicket (free attempts left), Ticket (Challenge Tickets), SeasonTs (ms, season end countdown),
//    DailyTicketMax, NextDailyTs (ms; NetCallbacks 256 subtracts one day, it is never displayed).
//  - Challenge list 9608 -> ApiArenaChallengeListAck: the ASYNCPVP branch (handler 6) only removes the own entry; a list of
//    at most 5 entries (or Robot = true) is shown as is, sorted by Rank. Bot names "LC_BATTLEFIELD_JJC_ROBOT1..5" are
//    localized by ConvertRobotName ("Governor 534534980").
//  - Defence 9612 -> CommAck (handler 15/0 checks Code OK); own troops sit in PosIdx 1..8, an enemy lineup is drawn at
//    8 + PosIdx (UIObjectAsyncPVPHUD proto 2 SetDefenseTroops), so lineups are stored with PosIdx 1..8.
//  - Fight 9610 -> ApiArenaFightAck (ArenaFightInfo; HUD 22/4). Skip toggle on: result page at once. Otherwise the HUD
//    plays FightId: "DUMMY" -> result page plus tip LC_BATTLEFIELD_JJC_UNUSUAL_NOTICE2; else FightId.FightId is a download
//    URL (FileDownloadManager -> eng.HttpRequest), the file must have eng.crc32 == tostring(Crc32) and decode as
//    ApiFTEFightNtf (Msgs = replay frames, AsyncPVPMgr proto 7/0); a failed download ends the battle without a result page.
//    End status (HUD proto 15) opens AsyncPVPVictory/AsyncPVPDeaft with AtkWin seen from the own side; rank line shows
//    AtkRank and |AtkRank + AtkRankDelta| (delta = previous - new rank).
//  - History 9613, defence view 9615, honour list 9623, info 9625 (LastBeChallangeTime = red dot stamp), backup info 9643.
//  - Reward mails: MailData.Type.ArenaRankRewardReport with body ArenaRewardMailReport (MailHandler proto 67).
public sealed class LocalArenaWire(VersionedProtocolAdapter protocol,LocalArenaStore store)
{
    public static readonly HashSet<string> Requests=new(StringComparer.Ordinal)
    {
        "ApiArenaRankListReq","ApiArenaChallengeListReq","ApiArenaFightReq","ApiArenaSetDefenceReq","ApiArenaHistoryReq","ApiArenaGetDefenceReq",
        "ApiArenaRankHistoryReq","ApiArenaInfoReq","ApiArenaBackUpInfoReq","ApiBattleMenuReq","ApiKingdomEvolutionReq","ApiHeroAssistQueryReq"
    };
    public const int BattleMenuArenaId=2; // battlemenu_unlock Id 2 (LC_BATTLEFIELD_JJC_NAME)
    public const string ReplayPath="/local-arena-replay/";
    public LocalArenaStore Store=>store;
    private LocalArenaSettings S=>store.Settings;
    public bool Handles(VersionedProtocolAdapter.GatewayFrame frame)=>frame.ApiName is { } name && Requests.Contains(name) && name switch
    {
        "ApiBattleMenuReq"=>S.BattleMenu,
        "ApiKingdomEvolutionReq"=>S.Evolution.Enabled,
        _=>true
    };
    private byte[] Comm(int api,int code)=>protocol.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});
    private static long L(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is { } v and not string and not System.Collections.IEnumerable?Convert.ToInt64(v,CultureInfo.InvariantCulture):0;
    private static bool Bool(IReadOnlyDictionary<string,object?> f,string k)=>f.GetValueOrDefault(k) is true;
    private static IEnumerable<IReadOnlyDictionary<string,object?>> List(IReadOnlyDictionary<string,object?> f,string k)=>
        f.GetValueOrDefault(k) is System.Collections.IEnumerable items and not string?items.OfType<IReadOnlyDictionary<string,object?>>():[];

    // ---------------------------------------------------------------- message builders
    public static Dictionary<string,object?> Brief(LocalArenaBrief b)=>new()
    {
        ["PlayerId"]=b.PlayerId,["Name"]=b.Name,["Avatar"]=b.Avatar,
        ["Alliance"]=new Dictionary<string,object?>{["Id"]=b.AllianceId,["Name"]=b.AllianceName,["Abbr"]=b.AllianceAbbr,["Logo"]=""},
        ["ServerId"]=1,["LastUpdateTs"]=0L,["StoredCoins"]=0d,["TotalPower"]=b.Power
    };
    private static Dictionary<string,object?> Hero(int id,int label,int level,int star,bool awaked,int formation)
    {
        var h=new Dictionary<string,object?>{["HeroId"]=id,["Label"]=label,["Level"]=level,["Awaked"]=awaked,["Star"]=star,["Skins"]=Array.Empty<object>()};
        if(formation>0)h["FormationId"]=formation;
        return h;
    }
    public static object[] Heroes(LocalArenaTroop t)
    {
        var list=new List<object>{Hero(t.HeroId,1,t.HeroLevel,t.HeroStar,t.Awaked,t.Formation)};
        if(t.Hero2>0)list.Add(Hero(t.Hero2,2,t.Hero2Level,t.Hero2Star,t.Hero2Awaked,0));
        return list.ToArray();
    }
    public Dictionary<string,object?> Troop(LocalArenaTroop t,int id)=>new()
    {
        ["Troop"]=new Dictionary<string,object?>
        {
            ["Heros"]=Heroes(t),
            ["Units"]=t.Units.OrderBy(u=>u.Key).Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,["Count"]=u.Value,["MaxCount"]=u.Value}).ToArray(),
            ["Id"]=id
        },
        ["PosIdx"]=t.PosIdx,["Power"]=store.Rules.Power(t.Units)
    };
    public Dictionary<string,object?> RankInfo(LocalArenaEntry e)=>new()
    {
        ["Player"]=Brief(e.Brief),["Score"]=e.Score,["Rank"]=e.Rank,["Power"]=e.Power,
        ["troops"]=e.Troops.Select((t,i)=>(object)Troop(t,i+1)).ToArray()
    };
    public Dictionary<string,object?> TicketInfo(LocalArenaTickets t)=>new()
    {
        ["DailyTicket"]=t.DailyFree,["Ticket"]=t.Tickets,["SeasonTs"]=t.SeasonEndMs,["DailyTicketMax"]=t.DailyMax,["NextDailyTs"]=t.NextDailyMs,["Forbid"]=false
    };
    public byte[] TicketNtf(long character)=>protocol.Frame("ApiArenaTicketNtf",TicketInfo(store.TicketsOf(character)));
    private object[] IdPosList()=>store.Rules.Positions.Select(p=>(object)new Dictionary<string,object?>
    {
        ["PosIdx"]=p.PosIdx,["Pos"]=new Dictionary<string,object?>{["X"]=p.X,["Y"]=p.Y},["Dir"]=new Dictionary<string,object?>{["X"]=p.DirX,["Y"]=p.DirY}
    }).ToArray();
    internal static Dictionary<string,object?> TroopResult(LocalArenaTroopResult r,LocalArenaTroop t,int id)=>new()
    {
        ["Heros"]=Heroes(t),["Total"]=r.Total,["BadHurt"]=0L,["Hurt"]=r.Lost,["Heal"]=r.Healed,["Kill"]=r.Kill,["TroopId"]=id,
        ["SkillKill"]=r.SkillKill,["HurtKill"]=Math.Max(0,r.Kill-r.SkillKill),["TroopType"]=0,["BadHurts"]=Array.Empty<object>(),["Hurts"]=Array.Empty<object>()
    };
    public static string FightUrl(string baseUrl,string key)=>baseUrl.TrimEnd('/')+ReplayPath+key;
    public Dictionary<string,object?> FightInfo(LocalArenaFightRecord r,uint crc,string? url)
    {
        var info=new Dictionary<string,object?>
        {
            ["AtkPlayer"]=Brief(r.Attacker),["DefPlayer"]=Brief(r.Defender),["AtkRank"]=r.AtkRank,["DefRank"]=r.DefRank,
            ["AtkRankDelta"]=r.AtkRankDelta,["DefRankDelta"]=r.DefRankDelta,["AtkScore"]=r.AtkScore,["DefScore"]=r.DefScore,
            ["AtkScoreDelta"]=r.AtkScoreDelta,["DefScoreDelta"]=r.DefScoreDelta,
            ["FightId"]=new Dictionary<string,object?>{["FightId"]=url??"DUMMY",["Crc32"]=url is null?0u:crc},
            ["AtkWin"]=r.AttackerWins,["Code"]=LocalArenaStore.Ok,
            ["AtkTroopsResult"]=r.AtkResults.Select((x,i)=>(object)TroopResult(x,r.AtkTroops[i],i+1)).ToArray(),
            ["DefTroopsResult"]=r.DefResults.Select((x,i)=>(object)TroopResult(x,r.DefTroops[i],i+1)).ToArray(),
            ["AtkTroops"]=r.AtkTroops.Select((t,i)=>(object)Troop(t,i+1)).ToArray(),
            ["DefTroops"]=r.DefTroops.Select((t,i)=>(object)Troop(t,i+1)).ToArray(),
            ["AtkPower"]=r.AtkPower,["DefPower"]=r.DefPower,["RunTick"]=r.Ticks
        };
        if(r.Loots.Length>0)info["Loots"]=new Dictionary<string,object?>{["Loots"]=r.Loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()};
        return info;
    }
    private Dictionary<string,object?> HistoryInfo(LocalArenaFightRecord r,uint crc,string? url)=>new()
    {
        ["FightId"]=new Dictionary<string,object?>{["FightId"]=url??"DUMMY",["Crc32"]=url is null?0u:crc},["TS"]=r.TimeMs,
        ["Attacker"]=Brief(r.Attacker),["Defender"]=Brief(r.Defender),["AtkWin"]=r.AttackerWins,
        ["AtkScoreDelta"]=r.AtkScoreDelta,["DefScoreDelta"]=r.DefScoreDelta,
        ["AtkTroopsResult"]=r.AtkResults.Select((x,i)=>(object)TroopResult(x,r.AtkTroops[i],i+1)).ToArray(),
        ["DefTroopsResult"]=r.DefResults.Select((x,i)=>(object)TroopResult(x,r.DefTroops[i],i+1)).ToArray(),
        ["AtkTroops"]=r.AtkTroops.Select((t,i)=>(object)Troop(t,i+1)).ToArray(),["DefTroops"]=r.DefTroops.Select((t,i)=>(object)Troop(t,i+1)).ToArray(),
        ["AtkPower"]=r.AtkPower,["DefPower"]=r.DefPower
    };
    public byte[] RewardMailBody(LocalArenaRankSnapshot snap,int rank,bool daily)
    {
        var brackets=daily?store.Rules.DailyRewards:store.Rules.SeasonRewards;
        var ranks=brackets.Take(5).Select(b=>(object)new Dictionary<string,object?>
        {
            ["RankD"]=b.RankFrom,["RankU"]=b.RankTo,
            ["Players"]=snap.Top.Where(e=>e.Rank>=b.RankFrom && e.Rank<=b.RankTo).Take(3).Select(e=>(object)new Dictionary<string,object?>
                {["Brief"]=Brief(e.Brief),["Rank"]=e.Rank,["Score"]=e.Score}).ToArray(),
            ["Loots"]=new Dictionary<string,object?>{["Loots"]=b.Loots.Select(l=>(object)new Dictionary<string,object?>{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray()}
        }).ToArray();
        return protocol.Encode("ArenaRewardMailReport",new Dictionary<string,object?>{["Ranks"]=ranks,["DailyReward"]=daily,["Rank"]=rank});
    }

    // ---------------------------------------------------------------- battle menu, kingdom evolution
    // Campaign menu row (also registered in LocalBattleMenu so the expedition's 7603 answer carries it) and the ticket fields.
    public Dictionary<string,object?> MenuEntry(long character)
    {
        var unlocked=store.Hall(character)>=S.UnlockCityHall;
        var battle=new Dictionary<string,object?>{["Id"]=BattleMenuArenaId,["Unlock"]=unlocked?3:2,["Episode"]=0,["Reward"]=false,["Order"]=3};
        if(!unlocked)battle["Reason"]=1; // LockReason Level
        return battle;
    }
    public Dictionary<string,object?> MenuFields(long character)
    {
        var tickets=store.TicketsOf(character);
        return new(){["ArenaTimes"]=tickets.DailyFree,["ArenaMaxTimes"]=tickets.DailyMax};
    }
    public byte[] BattleMenu(long character)
    {
        var fields=MenuFields(character);fields["Battle"]=new object[]{MenuEntry(character)};
        return protocol.Frame("ApiBattleMenuNtf",fields);
    }
    // Own rule: the kingdom milestones arena.evolution.achieved count as reached and arena.evolution.active as the current
    // one (EvolutionHandler protos 24/30: IsTaskFinished(id) = index(id) < index of the first Actived milestone).
    public byte[] Evolution()
    {
        var e=S.Evolution;
        var list=e.Achieved.Select(id=>(object)Milestone(id,false)).ToList();
        if(e.Active>0)list.Add(Milestone(e.Active,true));
        return protocol.Frame("ApiKingdomEvolutionNtf",new Dictionary<string,object?>{["Milestones"]=list.ToArray(),["IsLostLand"]=false,["LostLandId"]=0,["Key"]=0,["SchemaId"]=0});
    }
    private static Dictionary<string,object?> Milestone(int id,bool active)=>new()
    {
        ["Id"]=id,["Deadline"]=0L,["Closed"]=!active,["Achieved"]=!active,["CondVal"]=0L,["Require"]=0L,["Reward"]=0,["Contribution"]=0L,
        ["Cliamed"]=!active,["Alliances"]=Array.Empty<object>(),["Actived"]=active,["PlayerAchieved"]=!active,["TempleMembers"]=Array.Empty<object>(),
        ["Show"]=true,["Sides"]=Array.Empty<object>(),["Legions"]=Array.Empty<object>()
    };

    // ---------------------------------------------------------------- requests
    internal static List<LocalArenaStore.TroopRequest> TroopRequests(IReadOnlyDictionary<string,object?> f)
    {
        var list=new List<LocalArenaStore.TroopRequest>();
        foreach(var t in List(f,"Troops"))
        {
            var troop=t.GetValueOrDefault("Troop") as IReadOnlyDictionary<string,object?>??new Dictionary<string,object?>();
            int main=0,assist=0;
            foreach(var h in List(troop,"Heros"))
            {
                var id=(int)L(h,"HeroId");var label=(int)L(h,"Label");
                if(label==2)assist=id;else if(main==0)main=id;
            }
            var units=new Dictionary<int,long>();
            foreach(var u in List(troop,"Units"))
            {
                var id=(int)L(u,"UnitId");var count=L(u,"Count");
                if(count<=0)continue;
                units[id]=units.GetValueOrDefault(id)+count;
            }
            list.Add(new((int)L(t,"PosIdx"),main,assist,units));
        }
        return list;
    }
    public static string? ReplayBase {get;set;} // set at host start from the CHF address (arena.replay)

    // Head = resources, ItemEventId = item delivery between Head and Tail (ScoutFeatureSocket.HandleRewardReply).
    public LocalEventReply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        var api=frame.ApiId;
        switch(frame.ApiName)
        {
            case "ApiBattleMenuReq":return new(BattleMenu(character).Concat(Comm(api,LocalArenaStore.Ok)).ToArray(),0,[]);
            case "ApiKingdomEvolutionReq":return new(Evolution().Concat(Comm(api,LocalArenaStore.Ok)).ToArray(),0,[]);
            case "ApiArenaInfoReq":
            {
                var (attacked,lost)=store.AttackStamps(character);
                return new(protocol.Frame("ApiArenaInfoAck",new Dictionary<string,object?>{["LastBeChallangeTime"]=attacked,["LastLostBeChallangeTime"]=lost,["OpenNewLPvp"]=false}),0,[]);
            }
            // AutoSave true (AsyncPVPHandler protos 33/0, 34, 38): the canyon uses the live commanders, no DIY hero snapshot
            // (HeroDiyMode_PVP, 4337). AutoSave false would switch the lineup to the DIY hero list (client test arena-001).
            case "ApiArenaBackUpInfoReq":
                return new(protocol.Frame("ApiArenaBackUpInfoAck",new Dictionary<string,object?>{["SaveTime"]=0L,["ChangeTime"]=0L,["AutoSave"]=true,["DelTime"]=0L}),0,[]);
            // HeroAssistHandler proto 12/0 -> 13 HandleCurStage: a present CurStage (0 is true in Lua) dispatches
            // EVENT_ASSIST_STAGE_CHANGED; UIObjectSendTroopsMain proto 63/1 then runs SetLeftPatternsShow (proto 13, line 832
            // compares CurShowHeroNum) before the lineup page set CurShowHeroNum (proto 110) -> Lua error and client exit
            // when the canyon lineup opens (client test arena-001). Without CurStage the stage table keeps its defaults
            // (HeroAssistData: None 0, S10 2, TopKVK 2) and no event fires; the callback still runs.
            case "ApiHeroAssistQueryReq":
                return new(protocol.Frame("ApiHeroAssistQueryAck",new Dictionary<string,object?>()),0,[]);
        }
        // Lost Kingdom canyon (KVKPVP) is not part of local-arena-v1.
        if(Bool(f,"IsLostLandArena"))return new(Comm(api,5058),0,[]); // ArenaLostLandNotAvailable
        switch(frame.ApiName)
        {
            case "ApiArenaRankListReq":
            {
                var (self,top)=store.RankList(account,character);
                return new(protocol.Frame("ApiArenaRankListAck",new Dictionary<string,object?>
                {
                    ["Self"]=RankInfo(self.Entry),["Lists"]=top.Select(e=>(object)RankInfo(e)).ToArray(),["TicketInfo"]=TicketInfo(self.Tickets),
                    ["IdPosList"]=IdPosList(),["ArenaId"]=LocalArenaRules.ArenaId
                }),0,[]);
            }
            case "ApiArenaChallengeListReq":
            {
                var list=store.Challenge(account,character);
                return new(protocol.Frame("ApiArenaChallengeListAck",new Dictionary<string,object?>
                {
                    ["ChallengeList"]=list.Select(e=>(object)RankInfo(e)).ToArray(),["Robot"]=list.Any(e=>e.Bot)
                }),0,[]);
            }
            case "ApiArenaSetDefenceReq":return new(Comm(api,store.SetDefense(account,character,TroopRequests(f))),0,[]);
            case "ApiArenaGetDefenceReq":
            {
                var e=store.Defense(character,L(f,"TargetId"));
                return e is null?new(Comm(api,LocalArenaStore.NotFound),0,[]):new(protocol.Frame("ApiArenaGetDefenceAck",new Dictionary<string,object?>{["Info"]=RankInfo(e)}),0,[]);
            }
            case "ApiArenaHistoryReq":
                return new(protocol.Frame("ApiArenaHistoryAck",new Dictionary<string,object?>
                {
                    ["List"]=store.History(character).Select(h=>(object)HistoryInfo(h.Record,h.Crc,Url(h.Record.Key,h.Crc))).ToArray()
                }),0,[]);
            case "ApiArenaRankHistoryReq":
            {
                var daily=Bool(f,"Daily");
                var snaps=store.Snapshots(daily?"daily":"season",daily?7:4);
                // AsyncPVPHandler proto 13 (honour list): Id = floor(Id/10) is a day number, the tab date is
                // os.date("!*t",(Id-1)*DAY_SEC) of the settled day; UIObjectAsyncPVPHonorListPage matches SelfRank.Index with that day
                // number. Seconds as Id gave a date past os.date's range -> nil -> Lua error line 315 (client test inst100-001).
                static long Day(long endMs)=>endMs/86_400_000; // the settlement runs at 00:00 UTC after the day: (Day-1) = settled day
                return new(protocol.Frame("ApiArenaRankHistoryAck",new Dictionary<string,object?>
                {
                    ["Daily"]=daily,
                    ["Data"]=snaps.Select(s=>(object)new Dictionary<string,object?>{["Id"]=Day(s.EndMs)*10,["Data"]=s.Top.Take(10).Select(e=>(object)RankInfo(e)).ToArray()}).ToArray(),
                    ["SelfRank"]=snaps.Where(s=>s.Selves.ContainsKey(character)).Select(s=>(object)new Dictionary<string,object?>
                        {["Index"]=Day(s.EndMs),["Rank"]=(long)s.Selves[character].Rank,["Score"]=(long)s.Selves[character].Score}).ToArray()
                }),0,[]);
            }
            case "ApiArenaFightReq":return Fight(api,f,account,character);
            default:throw new InvalidDataException("Unhandled arena API");
        }
    }
    private string? Url(string key,uint crc)=>S.Replay && crc!=0 && ReplayBase is { Length:>0 } b?FightUrl(b,key):null;
    private LocalEventReply Fight(int api,IReadOnlyDictionary<string,object?> f,long account,long character)
    {
        var outcome=store.Fight(account,character,L(f,"TargetPlayerId"),TroopRequests(f));
        if(outcome.Code!=LocalArenaStore.Ok || outcome.Record is null)return new(Comm(api,outcome.Code),0,[]);
        uint crc=0;string? url=null;
        if(S.Replay && ReplayBase is { Length:>0 } && outcome.Battle is { } battle)
        {
            try
            {
                var replay=new LocalArenaReplay(protocol,store.Rules).Build(outcome.Record,battle);
                crc=LocalArenaReplay.Crc32(replay);
                store.SaveReplay(outcome.Record.Key,replay,crc);
                url=FightUrl(ReplayBase,outcome.Record.Key);
            }
            catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or ArgumentException or Npgsql.NpgsqlException){crc=0;url=null;}
        }
        var head=new MemoryStream();
        if(outcome.Reward is { Resources.Length:>0 } r)
            head.Write(protocol.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=r.Resources.OrderBy(v=>v.Type)
                .Select(v=>(object)new Dictionary<string,object?>{["Type"]=v.Type,["Value"]=v.After}).ToArray()}));
        var tail=new MemoryStream();
        tail.Write(protocol.Frame("ApiArenaFightAck",FightInfo(outcome.Record,crc,url)));
        tail.Write(TicketNtf(character));
        return new(head.ToArray(),outcome.Reward?.ItemEventId??0,tail.ToArray());
    }

    // ---------------------------------------------------------------- replay download (own HTTP route on the CHF host)
    // GET <CHF.Addr>local-arena-replay/<fight key>: the encoded FTEFightInfo of the fight (AsyncPVPMgr proto 7/0).
    public static string? ReplayBaseFromFixture(string fixture,LocalArenaSettings settings)
    {
        if(settings.ReplayBaseUrl.Length>0)return settings.ReplayBaseUrl;
        try
        {
            var root=JsonNode.Parse(fixture)!.AsObject();
            var others=JsonNode.Parse(root["Others"]!.GetValue<string>())!.AsObject();
            var addr=others["CHF"]?["Addr"]?.GetValue<string>();
            var first=addr?.Split(',',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries).FirstOrDefault();
            return first is not null && Uri.TryCreate(first,UriKind.Absolute,out var uri)?uri.GetLeftPart(UriPartial.Authority):null;
        }
        catch(Exception error) when(error is System.Text.Json.JsonException or InvalidOperationException or NullReferenceException){return null;}
    }
}

// Own rule local-arena-v1 replay (arena.replay.enabled, default off): a battle replay generated from the fight log in the
// shape the client plays through AsyncPVPMgr (proto 2 HandleTick / proto 10 NetCallbacks with the PVP session): one
// ApiSquareUpdateNtf per troop (Char.AllianceId 1 = attacker side, 2 = defender side, HUD proto 26 GetTroopInfo reads
// AllianceId/PlayerId/CharId/main and assistant commander of Troops[1]; only the first 30 messages register troops),
// per tick ApiAttackNtf for every pairing, updated squares, ApiCharDisappearNtf for defeated troops and ApiTickNtf.
// Positions: pvp_asynchronous_Postion PosIdx (attackers 1..8, defenders 8 + PosIdx), no marching inside the canyon.
// Not compared with original replays; the client test decides (fallback: replay off = FightId "DUMMY").
public sealed class LocalArenaReplay(VersionedProtocolAdapter protocol,LocalArenaRules rules)
{
    private const long AttackerBase=1000,DefenderBase=2000;
    // Client eng.crc32.crc32 (AsyncPVPMgr proto 7/0 compares it with tostring(FightId.Crc32)): reflected CRC-32, register 0,
    // final complement (= zlib.crc32(data, 0xffffffff), same as LocalChfTextFix.Crc32).
    private static readonly uint[] Table=Enumerable.Range(0,256).Select(i=>
    {
        var c=(uint)i;for(var bit=0;bit<8;bit++)c=(c&1)!=0?(c>>1)^0xedb88320u:c>>1;return c;
    }).ToArray();
    public static uint Crc32(ReadOnlySpan<byte> data)
    {
        uint crc=0;
        foreach(var b in data)crc=(crc>>8)^Table[(crc^b)&255];
        return ~crc;
    }
    public byte[] Build(LocalArenaFightRecord record,LocalArenaBattle battle)
    {
        var messages=new List<object>();
        var timestamp=record.TimeMs;
        void Add(string message,string api,Dictionary<string,object?> values)=>messages.Add(new Dictionary<string,object?>
            {["Api"]=protocol.ApiId(api),["EncodedPayload"]=protocol.Encode(message,values)});
        var fighters=battle.Fighters;
        static long CharId(int code)=>code>=100?DefenderBase+code-100:AttackerBase+code;
        static int Code(LocalArenaFighter f)=>f.Attacker?f.Slot:100+f.Slot;
        (float X,float Y,float Dx,float Dy) Pos(LocalArenaFighter f)
        {
            var p=rules.Position(f.Attacker?f.Troop.PosIdx:f.Troop.PosIdx+8);
            return(p.X,p.Y,p.DirX,p.DirY);
        }
        var counts=fighters.ToDictionary(Code,f=>f.StartTotal);
        void Square(LocalArenaFighter f,int tick,bool fighting)
        {
            var (x,y,dx,dy)=Pos(f);
            var brief=f.Attacker?record.Attacker:record.Defender;
            var id=CharId(Code(f));
            var count=counts[Code(f)];
            var start=f.StartTotal;
            var heroes=new List<object>{new Dictionary<string,object?>{["HeroId"]=f.Troop.HeroId,["Level"]=f.Troop.HeroLevel,["Star"]=f.Troop.HeroStar,
                ["Skills"]=Array.Empty<object>(),["Label"]=1,["Awaked"]=f.Troop.Awaked}};
            if(f.Troop.Hero2>0)heroes.Add(new Dictionary<string,object?>{["HeroId"]=f.Troop.Hero2,["Level"]=f.Troop.Hero2Level,["Star"]=f.Troop.Hero2Star,
                ["Skills"]=Array.Empty<object>(),["Label"]=2,["Awaked"]=f.Troop.Hero2Awaked});
            // Remaining units per type in proportion to the troop's start mix (display only).
            var units=f.Start.OrderBy(u=>u.Key).Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,
                ["Count"]=start<=0?0L:(long)Math.Round((double)count*u.Value/start),["MaxCount"]=u.Value}).ToArray();
            var sunits=f.Start.OrderBy(u=>u.Key).Select(u=>(object)new Dictionary<string,object?>{["UnitId"]=u.Key,
                ["Count"]=start<=0?0:(int)Math.Round((double)count*u.Value/start),["MaxCount"]=(int)Math.Min(int.MaxValue,u.Value)}).ToArray();
            Add("SquareUpdateNtf","ApiSquareUpdateNtf",new()
            {
                ["Square"]=new Dictionary<string,object?>
                {
                    ["Char"]=new Dictionary<string,object?>{["Id"]=id,["Type"]=1,["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y},["Radius"]=1f,
                        ["Dir"]=new Dictionary<string,object?>{["X"]=dx,["Y"]=dy},["AllianceId"]=f.Attacker?1L:2L},
                    ["PlayerId"]=brief.PlayerId,["Name"]=brief.Name,["State"]=1,["IsFighting"]=fighting,["TownCenterLevel"]=1,
                    ["Captain"]=new Dictionary<string,object?>{["PlayerId"]=brief.PlayerId,["PlayerName"]=brief.Name,["TroopId"]=id,["Heros"]=heroes.ToArray(),
                        ["Rage"]=new Dictionary<string,object?>{["Cur"]=(long)Math.Round(f.Skill?.Rage??0),["Max"]=(long)Math.Max(1,Math.Round(f.Skill?.RageMax??1000))},
                        ["SkillSystem"]=new Dictionary<string,object?>()},
                    ["Troops"]=new object[]{new Dictionary<string,object?>{["TroopId"]=id,["PlayerId"]=brief.PlayerId,["PlayerName"]=brief.Name,
                        ["Heros"]=LocalArenaWire.Heroes(f.Troop),["HeroLevel"]=f.Troop.HeroLevel,["TransferLimit"]=0,["TransferMax"]=0,["TransferUpdateTime"]=0L,
                        ["Units"]=units,["SUnits"]=sunits}}
                },
                ["Tick"]=tick
            });
        }
        void Tick(int tick)=>Add("TickNtf","ApiTickNtf",new(){["Tick"]=tick,["TickTS"]=timestamp+tick*1000L});
        foreach(var f in fighters)Square(f,0,false);
        Tick(0);
        var byCode=fighters.ToDictionary(Code);
        foreach(var t in battle.Log)
        {
            var hitsPerTarget=t.Hits.GroupBy(h=>h.To).ToDictionary(g=>g.Key,g=>g.Count());
            foreach(var h in t.Hits)
            {
                var from=byCode[h.From];var to=byCode[h.To];
                var (tx,ty,_,_)=Pos(to);var (ax,ay,_,_)=Pos(from);
                var damage=(int)Math.Min(int.MaxValue,h.Loss/Math.Max(1,hitsPerTarget[h.To]));
                var attack=new Dictionary<string,object?>
                {
                    ["Attacker"]=CharId(h.From),["Defender"]=CharId(h.To),["Pos"]=new Dictionary<string,object?>{["X"]=tx,["Y"]=ty},["Damage"]=damage,["CounterDamage"]=0,
                    ["Tick"]=t.Tick,["AtkPos"]=new Dictionary<string,object?>{["X"]=ax,["Y"]=ay},
                    ["SkillAttacks"]=Array.Empty<object>(),["CastSkills"]=Array.Empty<object>()
                };
                if(h.Cast is { } cast)
                {
                    attack["CastSkills"]=new object[]{new Dictionary<string,object?>{["HeroId"]=cast.HeroId,["Skill"]=cast.Skill.Class,["Defender"]=CharId(h.To)}};
                    attack["SkillAttacks"]=new object[]{new Dictionary<string,object?>{["SkillId"]=cast.Skill.Class,["HeroId"]=cast.HeroId,
                        ["Damages"]=new object[]{new Dictionary<string,object?>{["Defender"]=CharId(h.To),["DamageCnt"]=(long)Math.Round(cast.Damage)}},
                        ["Heals"]=cast.Healed>0?new object[]{new Dictionary<string,object?>{["Defender"]=CharId(h.From),["HealCnt"]=cast.Healed}}:Array.Empty<object>(),
                        ["Effects"]=Array.Empty<object>()}};
                }
                Add("AttackNtf","ApiAttackNtf",attack);
            }
            for(var i=0;i<fighters.Length;i++)counts[Code(fighters[i])]=t.Totals[i];
            foreach(var f in fighters.Where(f=>counts[Code(f)]>0 && t.Hits.Any(h=>h.From==Code(f) || h.To==Code(f))))Square(f,t.Tick,true);
            foreach(var code in t.Dead)
            {
                var f=byCode[code];var (x,y,_,_)=Pos(f);
                Add("CharDisappearNtf","ApiCharDisappearNtf",new(){["CharId"]=CharId(code),["Tick"]=t.Tick,["Dead"]=true,["DeadAnima"]=true,["SquareBeKilled"]=true,
                    ["PlayerId"]=(f.Attacker?record.Attacker:record.Defender).PlayerId,["Pos"]=new Dictionary<string,object?>{["X"]=x,["Y"]=y}});
            }
            Tick(t.Tick);
        }
        var last=battle.Log.Length==0?1:battle.Log[^1].Tick+1;
        foreach(var f in fighters.Where(f=>counts[Code(f)]>0))Square(f,last,false);
        Tick(last);
        return protocol.Encode("FTEFightInfo",new Dictionary<string,object?>{["Msgs"]=messages});
    }
}
