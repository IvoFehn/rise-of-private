using System.Globalization;
using Rok.Persistence;

// local-crystal-v1: KvKS4 crystal research (261-271, KvkS4CrystalHandler) and Crystal Factory (127-134).
public sealed partial class LocalEndgameWire
{
    private static readonly HashSet<int> CrystalApis=[261,263,265,267,270,127,128,130,133];
    private bool HandlesCrystal(int api)=>store.Settings.Crystal.Enabled && CrystalApis.Contains(api);

    // TechniqueNode: Id = tostring(Type) (client Upgrade/Cancel/End), Level = completed level, times in ms.
    private Dictionary<string,object?> Node(LocalEndgameStore.TechNode n)
    {
        var now=store.NowMs;
        return new(){["Id"]=n.Type.ToString(CultureInfo.InvariantCulture),["Type"]=n.Type,["Level"]=n.Level,["TotalTime"]=n.TotalMs,
            ["LeftTime"]=n.TotalMs>0?Math.Max(0,n.StartMs+n.TotalMs-now):0L,["StartTime"]=n.StartMs};
    }
    private static int TypeOf(IReadOnlyDictionary<string,object?>? f)=>int.TryParse(S(f,"Id"),NumberStyles.None,CultureInfo.InvariantCulture,out var t)?t:0;

    // CrystalInfoNtf: all six fields (CityBuildObjectCrystalFactory proto 10 does arithmetic on them).
    public byte[] CrystalInfo(long character)
    {
        var f=store.FactoryInfo(character);
        return protocol.Frame("ApiCrystalInfoNtf",new Dictionary<string,object?>
            {["Max"]=f.Max,["NeedTrans"]=f.NeedTrans,["CanPeak"]=f.CanPeak,["EndTm"]=f.EndS,["Speed"]=(long)f.Speed,["SettleTm"]=f.SettleS});
    }
    // ResourceNtf with the four city resources, gems, crystal and (local-amber-v1, while admitted) Heliamber (ResType 1-4, 5, 9, 18).
    public byte[] Resources(long character)
    {
        using var db=store.Open();
        long R(string kind)=>LocalEndgameStore.Scalar(db,null,"SELECT amount FROM resources WHERE character_id=$1 AND kind=$2",character,kind) as long? ?? 0;
        var res=new object[]{D(("Type",1),("Value",R("food"))),D(("Type",2),("Value",R("wood"))),D(("Type",3),("Value",R("stone"))),
            D(("Type",4),("Value",R("gold"))),D(("Type",5),("Value",R("gems"))),D(("Type",LocalEndgameStore.CrystalRes),("Value",store.Crystal(db,null,character)))};
        if(store.AmberActive(character))res=[..res,D(("Type",LocalEndgameStore.AmberRes),("Value",store.Balance(db,null,character,LocalEndgameStore.AmberRes)))];
        return protocol.Frame("ApiResourceNtf",D(("Res",res)));
    }
    // BuffNtf of the crystal research buffs (Key kvktechnique = buffcount_BuffSource 26). The client's HandleBuffNtf
    // replaces every cached entry of the key, so the frame always carries the complete group. Levels never drop
    // during a season, so no frame is sent while the group is empty (like the alliance technique buffs).
    public byte[] CrystalBuffs(long character)
    {
        var nodes=store.CrystalBuffEntries(character).Select(e=>(object)new Dictionary<string,object?>
        {
            ["Key"]=LocalEndgameStore.CrystalBuffSource+"."+e.TechniqueType.ToString(CultureInfo.InvariantCulture),
            ["Op"]=e.Op,["Type"]=e.BuffType,["Vf"]=e.Value,["Expire"]=0L
        }).ToArray();
        return nodes.Length==0?[]:protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>
            {["Key"]=LocalEndgameStore.CrystalBuffSource,["Buff"]=new Dictionary<string,object?>{["Nodes"]=nodes}});
    }
    // Season end (LocalEndgameStore.SeasonEnd) at ApiLoginReq before the login replies read the city, so the client never gets
    // a removed Crystal Mine, and before the first season action after the season changed within a session (a mine built in
    // the new season is never taken for a leftover). Once per season state and connection (this wire lives per socket).
    private long? _seasonKey;
    public bool SeasonChange(long character,Action? beforeMineRemoval=null)
    {
        if(!store.Settings.Crystal.Enabled && !store.Settings.Amber.Enabled)return false;
        var key=store.Season() is { } s?(s.Running?s.OpenMs:-s.State):0L;
        if(_seasonKey==key)return false;
        _seasonKey=key;
        return store.SeasonEnd(character,beforeMineRemoval);
    }
    // Requests that build, upgrade, reap or work with season resources.
    // local-amber-card-v1: DyConst can_build_green_crystal_ore (KVKPVECanyonHandler.CheckCanBuildIronWorks4, presence test).
    // ApiDyConstNtf replaces the whole client table, so the key joins the frame that carries every other const.
    public static byte[] MergeExtraMineDyConst(VersionedProtocolAdapter protocol,byte[] other,bool unlocked)
    {
        if(!unlocked)return other;
        var consts=new List<object>();
        if(other.Length>0 && protocol.TryDecodeFrame(other,out var frame,out _) && frame?.Fields?.GetValueOrDefault("Consts") is System.Collections.IEnumerable e)
            consts.AddRange(e.Cast<object>().Where(c=>c is IReadOnlyDictionary<string,object?> d && d.GetValueOrDefault("K") as string!=LocalShopExtras.AmberMineDyConst));
        consts.Add(new Dictionary<string,object?>{["K"]=LocalShopExtras.AmberMineDyConst,["V"]=1L});
        return protocol.Frame("ApiDyConstNtf",new Dictionary<string,object?>{["Consts"]=consts.ToArray()});
    }
    // A card claim (2109) too: the Heliamber card pays into the wallet, so the season end must run before (local-amber-card-v1);
    // the same for a Daybreak Trials fight and daily reward (local-amber-trials-v1, Heliamber loots).
    public static bool IsSeasonAction(VersionedProtocolAdapter.GatewayFrame frame)=>
        frame.ApiName is "ApiNewBuildingReq" or "ApiUpgradeBuildingReq" or "ApiProduceReapReq" || CrystalApis.Contains(frame.ApiId) || frame.ApiId==LocalShopExtras.CardDaily ||
        frame.ApiId is LocalAmberTrials.FightSrc or LocalAmberTrials.DailyReq;
    // Login: season-end removal first, then the balances of the active season resources (crystal factory state and buffs too).
    // Outside an active season the login sends both balances as 0 (a removal may have emptied them).
    public byte[] CrystalLogin(long character)
    {
        store.SeasonEnd(character);
        var crystal=store.CrystalActive(character);var amber=store.AmberActive(character);
        if(!crystal && !amber)return store.Settings.Crystal.Enabled || store.Settings.Amber.Enabled
            ?protocol.Frame("ApiResourceNtf",D(("Res",new object[]{D(("Type",LocalEndgameStore.CrystalRes),("Value",0L)),D(("Type",LocalEndgameStore.AmberRes),("Value",0L))}))):[];
        if(crystal)store.GrantTestCrystal(character);
        if(amber)store.GrantTestAmber(character);
        var bytes=Resources(character);
        return crystal?bytes.Concat(CrystalInfo(character)).Concat(CrystalBuffs(character)).ToArray():bytes;
    }
    private static void Refused(VersionedProtocolAdapter.GatewayFrame frame,int code)=>
        LocalRejectionLog.Report(frame.ApiName??frame.ApiId.ToString(CultureInfo.InvariantCulture),"crystal-code-"+code.ToString(CultureInfo.InvariantCulture));

    private Reply HandleCrystal(VersionedProtocolAdapter.GatewayFrame frame,long account,long character)
    {
        var f=frame.Fields;
        switch(frame.ApiId)
        {
            case 261:
                return new(protocol.Frame("ApiKVKTechniqueAck",D(("List",store.TechNodes(character).Select(n=>(object)Node(n)).ToArray()),("Max",1))));
            case 263:
            {
                // TechniqueUpgradeReq{Id=tostring(Type),Seckill,Discount}: Seckill = gem completion (own rule local-crystal-v1).
                var seckill=f?.GetValueOrDefault("Seckill") is true;
                var (code,node)=store.TechUpgrade(character,TypeOf(f),seckill);
                if(code!=1)return new(Ack(263,code));
                var reply=Resources(character).Concat(protocol.Frame("ApiKVKTechniqueUpgradeAck",Node(node!)));
                return new((seckill?reply.Concat(CrystalBuffs(character)):reply).ToArray(),true);
            }
            case 265:
            {
                var (code,node)=store.TechCancel(character,TypeOf(f));
                return code!=1?new(Ack(265,code)):new(Resources(character).Concat(protocol.Frame("ApiKVKTechniqueCancelProgAck",Node(node!))).ToArray(),true);
            }
            case 267: // TechniqueSeckillReq{Id}: running research completed for gems (local-seckill-v1 price of the remaining time)
            {
                var (code,node,_)=store.TechSeckill(character,TypeOf(f));
                return code!=1?new(Ack(267,code)):new(Resources(character).Concat(protocol.Frame("ApiKVKTechniqueSeckillAck",Node(node!))).Concat(CrystalBuffs(character)).ToArray(),true);
            }
            case 270:
            {
                var (code,node)=store.TechEnd(character,TypeOf(f));
                return code!=1?new(Ack(270,code)):new(protocol.Frame("ApiKVKTechniqueEndAck",Node(node!)).Concat(CrystalBuffs(character)).ToArray());
            }
            case 127: // callback ignores the payload; the state arrives as CrystalInfoNtf
                return new(store.CrystalActive(character)?Ack(127,1).Concat(CrystalInfo(character)).ToArray():Ack(127,8));
            case 130:
            {
                var code=store.CrystalTrans(character,(int)L(f,"Num"));
                if(code!=1)Refused(frame,code);
                return code!=1?new(Ack(130,code)):new(Resources(character).Concat(protocol.Frame("ApiCrystalTransAck",D())).Concat(CrystalInfo(character)).ToArray(),true);
            }
            case 133:
            {
                var code=store.CrystalCancel(character);
                if(code!=1)Refused(frame,code);
                return code!=1?new(Ack(133,code)):new(Resources(character).Concat(Ack(133,1)).Concat(CrystalInfo(character)).ToArray(),true);
            }
            case 128:
            {
                var (code,amount)=store.CrystalReap(character);
                if(code!=1){Refused(frame,code);return new(Ack(128,code));}
                var ids=f?.GetValueOrDefault("Ids") is System.Collections.IEnumerable e?e.Cast<object?>().OfType<string>().ToArray():[];
                var list=ids.Take(1).Select(id=>(object)D(("Id",id),("Res",D(("Type",LocalEndgameStore.CrystalRes),("Value",amount))))).ToArray();
                // Reap amount first, then the absolute balance (ResourceNtf) so a client-side addition cannot double it.
                return new(protocol.Frame("ApiCrystalReapAck",D(("List",list))).Concat(Resources(character)).Concat(CrystalInfo(character)).ToArray(),true);
            }
        }
        return new(Ack(frame.ApiId,8));
    }
}
