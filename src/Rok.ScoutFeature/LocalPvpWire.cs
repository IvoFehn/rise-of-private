using Rok.Persistence;

// Gateway side of local-pvp-v1 (docs/local-rules/pvp.md): rallies 1100/1101/1103/1108/
// 1110/1112/1113/1114/1115/1150/9997/3122, garrison 1164/1166/1168/1171/1370, city wall 1033/1034 and
// the login state (ShieldUpdateNtf 1006, CityWallNtf 1035). Attacks and reinforcement
// marches themselves are ordinary 1012/1007 marches (LocalMarchWire).
// Callback contracts (client Lua, read only): RallyHandler protos 1/0, 3/0 (ReinforceRallyAck
// or CommAck.Code), 6/0 (RallyListAck.RallyList/BeRallyList -> BuildRally 50, BuildRallyTargetInfo 49),
// UIObjectMapUIReinforcePopUp 7/0 (CharId, TroopCnt, ReinforceTroopLimit), UIObjectCityUIAlliCenter
// 11/0 (CommAck.Code), 12/0 (Troops, Marchs, TroopLimit, MarchLimit), UIObjectCityUICityWall 50/51.
public sealed class LocalPvpWire(LocalMarchService service)
{
    private VersionedProtocolAdapter P=>service.Protocol;
    public LocalMarchService Service=>service;
    // fix/rally-reach: 1150 AllianceAlertReq (login GameLoadingMgrStep 83/4, alliance war tab UIObjectAllianceRallyMain 1,
    // RallyListDetail 7/0) and the rally-detail actions 1113/1114 (WorldMapHandler 262/263) were never answered.
    public static bool Handles(int api)=>api is 1100 or 1101 or 1103 or 1108 or 1110 or 1112 or 1115 or 9997 or 3122 or 4514
        or 1150 or 1113 or 1114 or 1164 or 1166 or 1168 or 1171 or 1370 or 1033 or 1034
        or 4560 or 1056 or 1055 or 4311 or 4313 // feature/garrison: alliance-building unit filter, trading post (local-transport-v1)
        or 1181 // fix/garrison-2: member popup "Reinforce" (UIObjectAlliMemerListPopUpCMD 0 -> 0/5)
        or 8020 or 4861 or 4864; // local-pvp-v2: AlertReq (alert page), aggressive-rally building list / camp position
    public sealed record Reply(byte[] Bytes,bool StockChanged=false);
    private byte[] Ack(int api,int code)=>P.Frame("ApiCommAck",new Dictionary<string,object?>{["Api"]=api,["Code"]=code});

    public Reply Handle(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields??new Dictionary<string,object?>();
        var now=service.NowMs;
        switch(frame.ApiId)
        {
            case 1100:
            {
                var r=service.CreateRally(account,character,f);
                if(!r.Success)return new(Ack(1100,r.Code));
                service.RememberTag(r.March!.Id,f); // fix/garrison-4
                return new(Index(r.March!,now).Concat(Ack(1100,LocalMarchService.Ok)).ToArray(),StockChanged:true);
            }
            case 1108:
            {
                var r=service.JoinRally(account,character,f);
                if(!r.Success)return new(Ack(1108,r.Code));
                var m=r.March!;
                service.RememberTag(m.Id,f); // fix/garrison-4
                return new(P.Frame("ApiReinforceRallyAck",new Dictionary<string,object?>{["Square"]=service.Square(m,now)}).Concat(Index(m,now)).ToArray(),StockChanged:true);
            }
            case 1101:
            {
                var (mine,against)=service.RallyList(character);
                return new(P.Frame("ApiRallyListAck",new Dictionary<string,object?>
                {
                    ["RallyList"]=mine.Select(r=>(object)service.MapRally(r)).ToArray(),["BeRallyList"]=against.Select(r=>(object)service.MapRally(r)).ToArray()
                }));
            }
            case 1103:return new(Ack(1103,service.CancelRally(account,character)));
            case 1112:
                return new(Ack(1112,service.KickRallyMember(account,character,f.GetValueOrDefault("BeKickPlayerId") is long p?p:0,f.GetValueOrDefault("BeKickTroopId") is long t?t:0)));
            case 1110:case 1115:case 4514:
                return new(Ack(frame.ApiId,LocalMarchService.Forbidden)); // moving an existing troop into a rally / camp rallies: not part of local-pvp-v1
            case 1113:case 1114:
                return new(Ack(frame.ApiId,LocalMarchService.Forbidden)); // change rally captain / excluded unit types: not part of local-pvp-v1
            case 1150:
                // RallyHandler 11/0 reads only List. local-pvp-v2: attacks/scouts against members of the own alliance (empty without v2).
                return new(P.Frame("ApiAllianceAlertAck",new Dictionary<string,object?>{["List"]=service.AllianceAlerts(character).Cast<object>().ToArray()}));
            case 8020:
                // local-pvp-v2: AlertHandler.AlertReq (UIObjectAllUIAlertPage opened) waits for CommAck; the current own alerts come first.
                if(service.Pvp?.Details is null)return new(Ack(8020,LocalMarchService.Forbidden));
                return new(service.AlertListFrame(character).Concat(Ack(8020,LocalMarchService.Ok)).ToArray());
            case 4861:
                // RallyHandler 77/0: GetCanAggressiveRallyCharAck.List -> BuildCanAggressiveCampBuildingData; an empty list shows the
                // client's own hint (LC_ERROR_NETWORK_ERROR_9196). Own rule local-pvp-v2: no aggressive-rally camps outside the KvK.
                if(service.Pvp?.Details is not {AggressiveRallyAnswers:true})return new(Ack(4861,LocalMarchService.Forbidden));
                return new(P.Frame("ApiGetCanAggressiveRallyCharAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()}));
            case 4864:
            {
                // RallyHandler 79/0 reads only pos: the position of the asked map object (own rule, no separate camp).
                if(service.Pvp?.Details is not {AggressiveRallyAnswers:true})return new(Ack(4864,LocalMarchService.Forbidden));
                var at=f.GetValueOrDefault("CharId") is long id?service.World.Registry.Get(id):null;
                return new(P.Frame("ApiGetAggressiveRallyCampPosAck",new Dictionary<string,object?>{["pos"]=LocalMarchService.Pos(at?.X??0,at?.Y??0)}));
            }
            case 9997:
                return new(P.Frame("ApiRallyPrecheckAck",new Dictionary<string,object?>{["Rallied"]=f.GetValueOrDefault("TargetId") is long target && service.Rallied(character,target)}));
            case 3122:
                return new(P.Frame("ApiGuestRallyListAck",new Dictionary<string,object?>{["List"]=Array.Empty<object>()}));
            case 1164:
            {
                var (limit,_)=service.ReinforceBrief(WorldCharIds.Castle(character));
                var inside=service.Reinforcements(character,false);var coming=service.Reinforcements(character,true);
                return new(P.Frame("ApiReinforceTroopAck",new Dictionary<string,object?>
                {
                    ["TroopLimit"]=limit,["MarchLimit"]=50,["Troops"]=inside.Select(m=>(object)service.Troop(m)).ToArray(),
                    ["Marchs"]=coming.Select(m=>(object)service.Square(m,now)).ToArray()
                }));
            }
            case 1166:
                return new(P.Frame("ApiReinforceHistoryAck",new Dictionary<string,object?>{["Historys"]=service.ReinforceHistory(character)
                    .Select(h=>(object)new Dictionary<string,object?>{["Avatar"]="",["TroopCnt"]=h.Count,["UpdateTime"]=h.Ms,["Name"]=h.Name}).ToArray()}));
            case 1168:
            case 1370:
            {
                if(f.GetValueOrDefault("TroopId") is not long troop)return new(Ack(frame.ApiId,LocalMarchService.BadParam));
                if(frame.ApiId==1370 && f.GetValueOrDefault("CharId") is long castle && castle!=WorldCharIds.Castle(character))return new(Ack(1370,LocalMarchService.Forbidden));
                return new(Ack(frame.ApiId,service.SendReinforcementHome(account,character,troop).Code));
            }
            case 1171:
            {
                var id=f.GetValueOrDefault("CharId") is long c?c:0;
                var (limit,count)=service.ReinforceBrief(id);
                return new(P.Frame("ApiReinforceBriefAck",new Dictionary<string,object?>{["CharId"]=id,["ReinforceTroopLimit"]=limit,["TroopCnt"]=count}));
            }
            case 1181:
            {
                // Clienttest ct-garrison-011: alliance member popup -> REINFORCE sent 1181 and waited. UIObjectAlliMemerListPopUpCMD 0/5 reads
                // PlayerCastleAck.CastleCharId (WorldMapHandler.BuildCharId) and opens CastleReinforceMainPage (1171 ReinforceBriefReq).
                var player=f.GetValueOrDefault("PlayerId") is long pid?pid:0;
                var castle=service.PlayerCastle(player);
                if(castle is null)return new(Ack(1181,LocalMarchService.TargetNoFound));
                return new(P.Frame("ApiPlayerCastleAck",new Dictionary<string,object?>{["PlayerId"]=player,["CastleCharId"]=castle.Value}));
            }
            case 4560:
            {
                // MapReinforceRemUnitReq (AllianceHandler 195; UIObjectAllianceFlagConstructMainPage 20, UIObjectAlliReinforceMainPage 11):
                // 195/0 reads only Code (else EVENT_CHANGE_MAP_REINFORCE_REM_UNIT_FAIL). local-alliance-territory-v1 stores the unit
                // filter of the own castle or an own alliance building and echoes it (MapReinforceRemUnitNtf 4561); others stay refused.
                if(service.Territory is not { } territory || f.GetValueOrDefault("CharId") is not long filtered)return new(Ack(4560,LocalMarchService.Forbidden));
                var types=(f.GetValueOrDefault("RemUnitTypeList") as System.Collections.IEnumerable)?.Cast<object?>().Select(v=>Convert.ToInt32(v)).ToArray()??[];
                var code=territory.SetRemUnits(account,character,filtered,types);
                if(code!=LocalMarchService.Ok)return new(Ack(4560,code));
                return new(P.Frame("ApiMapReinforceRemUnitNtf",new Dictionary<string,object?>{["CharId"]=filtered,["RemUnitTypeList"]=types.Distinct().Order().Cast<object>().ToArray()})
                    .Concat(Ack(4560,LocalMarchService.Ok)).ToArray());
            }
            case 4313:
            {
                // CarriageHandler 18/0 (login step 83/4) reads only the limits.
                var (enable,limit)=service.TransportStat();
                // local-pvp-v2: SnatchLimit = daily plunder limit (shown by the client as plunder limit, CarriageHandler.GetSnatchLimit).
                var snatch=service.Pvp is {Details.PlunderLimitEnabled:true} pr?pr.PlunderDailyLimit:limit;
                return new(P.Frame("ApiRssTransportStatAck",new Dictionary<string,object?>{["Enable"]=enable,["TransportLimit"]=limit,["SnatchLimit"]=snatch,
                    ["LostlandTransportLimit"]=limit,["LostlandSnatchLimit"]=limit}));
            }
            case 4311:
            {
                // CarriageHandler 15/0 and 16/0: BaseRate, DynamicRate, Space, Param, TransportNum, SnatchNum.
                var (rate,received)=service.CarriageTaxRate(character,f.GetValueOrDefault("TargetId") is long taxTarget?taxTarget:0);
                return new(P.Frame("ApiCarriageTaxRateAck",new Dictionary<string,object?>{["BaseRate"]=(float)rate,["DynamicRate"]=0f,["Space"]=0,["Param"]=0f,
                    ["TransportNum"]=received,["SnatchNum"]=0L}));
            }
            case 1056:
            {
                // CarriageHandler 1/0 reads Code (296 shows "target has no trading post"); success adds the carriage.
                var r=service.DispatchCarriage(account,character,f);
                if(r.Code!=LocalMarchService.Ok)return new(P.Frame("ApiDispatchCarriageAck",new Dictionary<string,object?>{["Code"]=r.Code}));
                return new(P.Frame("ApiDispatchCarriageAck",new Dictionary<string,object?>{["Code"]=LocalMarchService.Ok,["Carriage"]=service.CarriageMap(r.Carriage!)}),StockChanged:true);
            }
            case 1055:
                // CarriageHandler 2: recall; no callback reads the answer (CommAck for the request bookkeeping).
                return new(Ack(1055,service.RecallCarriage(account,character,f.GetValueOrDefault("CarriageId") is long cid?cid:0)));
            case 1033:
            {
                var (code,city,gems)=service.Extinguish(account,character);
                if(code!=LocalMarchService.Ok)return new(Ack(1033,code));
                return new(P.Frame("ApiResourceNtf",new Dictionary<string,object?>{["Res"]=new object[]{new Dictionary<string,object?>{["Type"]=5,["Value"]=gems??0}}})
                    .Concat(WallFrame(city!)).Concat(Ack(1033,LocalMarchService.Ok)).ToArray());
            }
            case 1034:
            {
                var (code,city)=service.RepairWall(account,character);
                if(code!=LocalMarchService.Ok)return new(Ack(1034,code));
                return new(WallFrame(city!).Concat(Ack(1034,LocalMarchService.Ok)).ToArray());
            }
        }
        return new(Ack(frame.ApiId,LocalMarchService.Forbidden));
    }
    // ApiUseItemReq (100) {Id,Cnt=1} with a peace shield item (items_items OpType 8).
    public int? ShieldItem(VersionedProtocolAdapter.GatewayFrame request)
    {
        if(request.ApiId!=100 || service.Pvp is not {Settings.ShieldEnabled:true} rules || !request.PayloadFullyKnown || request.PayloadHasDuplicateScalars ||
           request.Fields is not { } f || f.GetValueOrDefault("Id") is not int id || !rules.ShieldItems.ContainsKey(id))return null;
        return id;
    }
    public byte[] ItemDenial(int api,int code)=>Ack(api,code);
    public (byte[]? Denial,byte[]? After,long ItemEventId) UseShield(VersionedProtocolAdapter.GatewayFrame request,long account,long character,
        Rok.CityUpgradeV286.CityUpgradeStore cities,string key)
    {
        var id=ShieldItem(request)??throw new InvalidOperationException("No shield item");
        var count=request.Fields!.GetValueOrDefault("Cnt") switch{long l=>l,int i=>i,_=>1};
        if(count!=1)return(Ack(100,LocalMarchService.BadParam),null,0); // own rule: one shield at a time
        var item=service.Pvp!.ShieldItems[id];
        var result=cities.UseShieldItem(account,character,id,item.Seconds,service.Pvp.Revision,key,
            (db,tx,now)=>service.ShieldDenial(db,tx,character,now),
            (db,tx,now)=>service.ApplyShield(db,tx,account,character,id,item.Seconds,key,now));
        if(!result.Success)return(Ack(100,result.Code),null,0);
        var city=service.CityState(character);
        return(null,service.ShieldFrame(city).Concat(Ack(100,LocalMarchService.Ok)).ToArray(),result.ItemEventId);
    }
    private byte[] Index(LocalMarch m,long now)=>P.Frame("ApiPlayerTroopIndexNtf",new Dictionary<string,object?>{["List"]=new object[]{service.Index(m,now)}});
    public byte[] WallFrame(LocalPvpCity city)=>service.CityWallFrame(city);
    // Login: own shield and wall state.
    public byte[] Login(long character)=>service.PvpLoginFrames(character);

    // local-pvp-v2: kill points and statistics in every profile reply (ApiPlayerInfoAck of the own and of foreign players):
    // Player.Kill/KillScore and Fight.UnitKill/UnitKillScore/UnitLost/FightWin/FightLose/TiersKill/TiersKillScore
    // (PlayerInfoFight, profile statistics page). Only exactly re-encodable frames are rewritten.
    public byte[] Prepare(byte[] bytes)
    {
        if(service.Pvp?.Details is not {KillStatsEnabled:true} || bytes.Length==0)return bytes;
        var frames=new List<(VersionedProtocolAdapter.GatewayFrame Frame,int Offset,int Length)>();
        try
        {
            for(var at=0;at<bytes.Length;)
            {
                if(!P.TryDecodeFrame(bytes.AsSpan(at),out var frame,out var used) || frame is null || used<=0)return bytes;
                frames.Add((frame,at,used));at+=used;
            }
        }
        catch(Exception error) when(error is InvalidDataException or KeyNotFoundException or FormatException){return bytes;}
        if(!frames.Any(x=>x.Frame.ApiName=="ApiPlayerInfoAck"))return bytes;
        using var output=new MemoryStream();
        foreach(var (frame,offset,length) in frames)
        {
            var original=bytes.AsSpan(offset,length);
            output.Write(frame.ApiName=="ApiPlayerInfoAck"?PatchProfile(frame,original)??original.ToArray():original.ToArray());
        }
        return output.ToArray();
    }
    private byte[]? PatchProfile(VersionedProtocolAdapter.GatewayFrame frame,ReadOnlySpan<byte> original)
    {
        if(frame.Fields is null)return null;
        var fields=frame.Fields.ToDictionary(p=>p.Key,p=>p.Value);
        if(!P.Frame(frame.ApiName!,fields).AsSpan().SequenceEqual(original))return null;
        if(fields.GetValueOrDefault("Player") is not Dictionary<string,object?> player || player.GetValueOrDefault("PlayerId") is not long id ||
           WorldCharIds.KindOf(id)!=WorldObjectKind.Castle)return null;
        var stats=service.KillStats(WorldCharIds.CharacterOfCastle(id));
        fields["Player"]=new Dictionary<string,object?>(player){["Kill"]=stats.Kill,["KillScore"]=stats.Score};
        var fight=fields.GetValueOrDefault("Fight") is Dictionary<string,object?> f?new Dictionary<string,object?>(f):new Dictionary<string,object?>
            {["UnitHealing"]=0L,["PowerPeak"]=0L,["ScoutTimes"]=0L};
        fight["UnitKill"]=stats.Kill;fight["UnitKillScore"]=stats.Score;fight["UnitLost"]=stats.Lost;fight["FightWin"]=stats.Wins;fight["FightLose"]=stats.Losses;
        fight["TiersKill"]=Enumerable.Range(1,5).Select(t=>(object)new Dictionary<string,object?>{["Tier"]=t,["Kill"]=stats.Kills[t-1]}).ToArray();
        fight["TiersKillScore"]=Enumerable.Range(1,5).Select(t=>(object)new Dictionary<string,object?>{["Tier"]=t,["KillScore"]=stats.Scores[t-1]}).ToArray();
        fields["Fight"]=fight;
        return P.Frame(frame.ApiName!,fields);
    }
}
