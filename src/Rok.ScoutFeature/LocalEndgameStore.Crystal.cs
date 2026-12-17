using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rule local-crystal-v1 (docs/local-rules/endgame.md): crystal resource (ResType.Crystal 9), Crystal
// Factory (building type 43: building_Transform ProduceSpeed/TransformLimit, kvk_const *Cost) and Crystal
// Technology (building type 44, technique_crystaltechnique of the season schema). Active only while the
// KvK season of the character runs (client gate LostLandHandler.IsKvkConquerModeOpen).
public sealed partial class LocalEndgameStore
{
    public const string CrystalRevision="local-crystal-v1";
    public const int CrystalFactoryType=43,CrystalTechType=44,CrystalRes=9;
    private Dictionary<(int Type,int Level),Dictionary<string,JsonElement>> _crystalTech=new();
    private Dictionary<int,(int Speed,int Limit)> _factory=new();
    private (int Food,int Wood,int Stone,int Coin,int Min) _transCost=(3,3,3,3,10);
    public int CrystalSchema {get;private set;}

    public void InitializeCrystal(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        if(!Settings.Crystal.Enabled)return;
        // WorldMapHandler.ConvertGamedataSchema: schema_version_Version[ID].technique_crystaltechnique, else unchanged.
        var map=table("schema_version_Version").FirstOrDefault(r=>r["ID"].GetInt32()==Settings.Kvk.Schema);
        CrystalSchema=map is not null && map.TryGetValue("technique_crystaltechnique",out var s) && s.ValueKind==JsonValueKind.Number && s.GetInt32()>0?s.GetInt32():Settings.Kvk.Schema;
        _crystalTech=table("technique_crystaltechnique").Where(r=>r["Schema"].GetInt32()==CrystalSchema)
            .ToDictionary(r=>(r["Type"].GetInt32(),r["Level"].GetInt32()));
        if(_crystalTech.Count==0)throw new InvalidDataException($"technique_crystaltechnique has no rows for schema {CrystalSchema} (endgame.kvk.schema {Settings.Kvk.Schema})");
        _factory=table("building_Transform").Where(r=>r["Type"].GetInt32()==CrystalFactoryType)
            .ToDictionary(r=>r["Level"].GetInt32(),r=>(r["ProduceSpeed"].GetInt32(),r["TransformLimit"].GetInt32()));
        int K(string key,int fallback)=>table("kvk_const").FirstOrDefault(r=>r["Key"].GetString()==key) is { } row?ConstInt(row["Value"]):fallback;
        _transCost=(K("FoodCost",3),K("WoodCost",3),K("StoneCost",3),K("CoinCost",3),K("Transform_MinLimit",10));
        // Original buff identities and ops for the crystal research buffs; without the table no crystal buff is sent.
        try{_buffOps=table("buffcount_BuffCount").Where(r=>r["BuffId"].GetInt32()>0).GroupBy(r=>r["BuffId"].GetInt32()).ToDictionary(g=>g.Key,g=>g.First()["Op"].GetInt32());}
        catch(Exception e) when(e is InvalidOperationException or KeyNotFoundException or InvalidDataException){_buffOps=new();}
    }
    private static void InitializeCrystalSchema(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"CREATE TABLE IF NOT EXISTS local_crystal_wallet(character_id bigint PRIMARY KEY REFERENCES characters(id),amount bigint NOT NULL CHECK(amount>=0),updated_ms bigint NOT NULL)");
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_crystal_factory(character_id bigint PRIMARY KEY REFERENCES characters(id),
             need_trans integer NOT NULL CHECK(need_trans>=0),can_peak integer NOT NULL CHECK(can_peak>=0),settle_s bigint NOT NULL,updated_ms bigint NOT NULL)
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_crystal_tech(character_id bigint NOT NULL REFERENCES characters(id),type integer NOT NULL,level integer NOT NULL CHECK(level>=0),
             start_ms bigint NOT NULL DEFAULT 0,total_ms bigint NOT NULL DEFAULT 0,paid bigint NOT NULL DEFAULT 0,PRIMARY KEY(character_id,type))
            """);
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_crystal_ops(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,character_id bigint NOT NULL REFERENCES characters(id),
             kind text NOT NULL,detail jsonb NOT NULL,created_ms bigint NOT NULL,rule_revision text NOT NULL)
            """);
    }

    public bool CrystalActive(long character)=>Settings.Crystal.Enabled && Season() is {Running:true} && MyLostLandId(character)!=0;
    public static int BuildingLevel(NpgsqlConnection db,NpgsqlTransaction? tx,long character,int type)=>
        Scalar(db,tx,"SELECT max(level) FROM buildings WHERE character_id=$1 AND kind=$2",character,type.ToString(CultureInfo.InvariantCulture)) is int l?l:0;
    public long Crystal(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>Scalar(db,tx,"SELECT amount FROM local_crystal_wallet WHERE character_id=$1",character) as long? ?? 0;
    public long Crystal(long character){using var db=_data.OpenConnection();return Crystal(db,null,character);}
    private static void AddCrystal(NpgsqlConnection db,NpgsqlTransaction tx,long character,long delta,long now)
    {
        Exec(db,tx,"INSERT INTO local_crystal_wallet(character_id,amount,updated_ms) VALUES($1,0,$2) ON CONFLICT DO NOTHING",character,now);
        if(Exec(db,tx,"UPDATE local_crystal_wallet SET amount=amount+$2,updated_ms=$3 WHERE character_id=$1 AND amount+$2>=0",character,delta,now)!=1)
            throw new InvalidOperationException("Crystal balance");
    }
    private void Op(NpgsqlConnection db,NpgsqlTransaction tx,long character,string kind,object detail,long now)=>
        Exec(db,tx,"INSERT INTO local_crystal_ops(character_id,kind,detail,created_ms,rule_revision) VALUES($1,$2,$3::jsonb,$4,$5)",character,kind,JsonSerializer.Serialize(detail),now,CrystalRevision);

    // Plainly labelled once-only test crystal (endgame.crystalTech.testCrystalGrant); never a game reward.
    public void GrantTestCrystal(long character)
    {
        if(!Settings.Crystal.Enabled || Settings.Crystal.TestCrystalGrant<=0)return;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_crystal_ops WHERE character_id=$1 AND kind='explicit-test-crystal')",character) is true)return;
        var now=NowMs;AddCrystal(db,tx,character,Settings.Crystal.TestCrystalGrant,now);
        Op(db,tx,character,"explicit-test-crystal",new{Purpose="explicit-local-crystal-test",EarnedReward=false,Amount=Settings.Crystal.TestCrystalGrant},now);
        tx.Commit();
    }

    // ---- factory ---------------------------------------------------------------------------------
    public sealed record FactoryState(int Max,int NeedTrans,int CanPeak,long SettleS,int Speed,long EndS);
    private FactoryState Factory(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long nowS,bool settle)
    {
        var level=BuildingLevel(db,tx,character,CrystalFactoryType);
        var (speed,limit)=_factory.GetValueOrDefault(Math.Max(1,level),(0,0));
        int need=0,peak=0;long settled=nowS;
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT need_trans,can_peak,settle_s FROM local_crystal_factory WHERE character_id=$1",character))
        using(var r=c.ExecuteReader())if(r.Read()){need=r.GetInt32(0);peak=r.GetInt32(1);settled=r.GetInt64(2);}
        // CityBuildObjectCrystalFactory / KvkS4CrystalHandler proto 1: produced = min(floor(now - SettleTm) * Speed/3600, NeedTrans).
        var produced=(int)Math.Min(need,Math.Max(0,nowS-settled)*speed/3600);
        if(settle && tx is not null)
        {
            need-=produced;peak+=produced;settled=nowS;
            Exec(db,tx,"""
                INSERT INTO local_crystal_factory(character_id,need_trans,can_peak,settle_s,updated_ms) VALUES($1,$2,$3,$4,$5)
                ON CONFLICT(character_id) DO UPDATE SET need_trans=EXCLUDED.need_trans,can_peak=EXCLUDED.can_peak,settle_s=EXCLUDED.settle_s,updated_ms=EXCLUDED.updated_ms
                """,character,need,peak,settled,nowS*1000);
        }
        var end=speed>0 && need>0?settled+(long)Math.Ceiling(need*3600.0/speed):0;
        return new(limit,need,peak,settled,speed,end);
    }
    public FactoryState FactoryInfo(long character){using var db=_data.OpenConnection();return Factory(db,null,character,NowMs/1000,false);}
    // Res cost per crystal from kvk_const (3 each of food/wood/stone/gold); Num >= Transform_MinLimit.
    public int CrystalTrans(long character,int num)
    {
        if(!CrystalActive(character))return 8;
        if(num<_transCost.Min)return 4;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        if(BuildingLevel(db,tx,character,CrystalFactoryType)<1)return 8;
        var now=NowMs;var f=Factory(db,tx,character,now/1000,true);
        if(f.NeedTrans+num>f.Max)return 4;
        var costs=new[]{("food",(long)_transCost.Food*num),("wood",(long)_transCost.Wood*num),("stone",(long)_transCost.Stone*num),("gold",(long)_transCost.Coin*num)};
        foreach(var (kind,cost) in costs)
            if(Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,kind,cost)!=1)return 110; // GsResNotEnough
        Exec(db,tx,"UPDATE local_crystal_factory SET need_trans=need_trans+$2 WHERE character_id=$1",character,num);
        Op(db,tx,character,"trans",new{Num=num,Costs=costs.ToDictionary(c=>c.Item1,c=>c.Item2)},now);
        tx.Commit();return 1;
    }
    // Client text CRYSTAL_STOP_TRANSFORM_DESC: cancelling refunds only 50% of the resource cost of the not yet
    // converted part (whole units, rounded down).
    public int CrystalCancel(long character)
    {
        if(!CrystalActive(character))return 8;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        var now=NowMs;var f=Factory(db,tx,character,now/1000,true);
        if(f.NeedTrans>0)
        {
            var refunds=new[]{("food",_transCost.Food),("wood",_transCost.Wood),("stone",_transCost.Stone),("gold",_transCost.Coin)}
                .ToDictionary(p=>p.Item1,p=>(long)p.Item2*f.NeedTrans/2);
            foreach(var (kind,refund) in refunds)
                Exec(db,tx,"UPDATE resources SET amount=amount+$3 WHERE character_id=$1 AND kind=$2",character,kind,refund);
            Exec(db,tx,"UPDATE local_crystal_factory SET need_trans=0 WHERE character_id=$1",character);
            Op(db,tx,character,"cancel",new{Cancelled=f.NeedTrans,Refunds=refunds},now);
        }
        tx.Commit();return 1;
    }
    public (int Code,long Amount) CrystalReap(long character)
    {
        if(!CrystalActive(character))return(8,0);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        var now=NowMs;var f=Factory(db,tx,character,now/1000,true);
        if(f.CanPeak<=0){tx.Commit();return(1,0);}
        Exec(db,tx,"UPDATE local_crystal_factory SET can_peak=0 WHERE character_id=$1",character);
        AddCrystal(db,tx,character,f.CanPeak,now);
        Op(db,tx,character,"reap",new{Amount=f.CanPeak},now);
        tx.Commit();return(1,f.CanPeak);
    }

    // ---- crystal technology ----------------------------------------------------------------------
    public sealed record TechNode(int Type,int Level,long StartMs,long TotalMs);
    public IReadOnlyList<TechNode> TechNodes(long character)
    {
        CompleteDueTech(character);
        using var db=_data.OpenConnection();var list=new List<TechNode>();
        using var c=WorldObjectRegistry.Cmd(db,null,"SELECT type,level,start_ms,total_ms FROM local_crystal_tech WHERE character_id=$1 ORDER BY type",character);
        using var r=c.ExecuteReader();while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3)));
        return list;
    }
    private TechNode? Node(NpgsqlConnection db,NpgsqlTransaction tx,long character,int type)
    {
        using var c=WorldObjectRegistry.Cmd(db,tx,"SELECT type,level,start_ms,total_ms FROM local_crystal_tech WHERE character_id=$1 AND type=$2 FOR UPDATE",character,type);
        using var r=c.ExecuteReader();return r.Read()?new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3)):null;
    }
    // Diagnostic reason of every refused crystal research command (host log, never payloads or names).
    private static (int Code,TechNode? Node) Refuse(string api,int code,string reason,int type,string? extra=null)
    {
        LocalRejectionLog.Report(api,reason,type,extra:"code="+code.ToString(CultureInfo.InvariantCulture)+(extra is null?"":" "+extra));
        return(code,null);
    }
    // Research time: CostTime s x endgame.crystalTech.testDurationFactor (explicit test aid, default 1), at least 1 s.
    public long TechDurationMs(Dictionary<string,JsonElement> row)=>
        Math.Max(1000L,(long)Math.Round(row["CostTime"].GetInt64()*1000*Settings.Crystal.TestDurationFactor,MidpointRounding.AwayFromZero));
    public long? TechDurationMs(int type,int level)=>_crystalTech.TryGetValue((type,level),out var row)?TechDurationMs(row):null;
    // Due research completes even when the client never sends 270 (the single research slot is freed).
    private void CompleteDueTech(long character)
    {
        if(!Settings.Crystal.Enabled)return;
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();var now=NowMs;
        var due=new List<TechNode>();
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT type,level,start_ms,total_ms FROM local_crystal_tech WHERE character_id=$1 AND total_ms>0 AND start_ms+total_ms<=$2 FOR UPDATE",character,now))
        using(var r=c.ExecuteReader())while(r.Read())due.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3)));
        foreach(var n in due)
        {
            Exec(db,tx,"UPDATE local_crystal_tech SET level=level+1,start_ms=0,total_ms=0,paid=0 WHERE character_id=$1 AND type=$2",character,n.Type);
            Op(db,tx,character,"tech-end",new{n.Type,Level=n.Level+1,Lazy=true},now);
        }
        tx.Commit();
    }
    // Codes: KvkXTechPreLevelLocked 432, KvkXTechResNotEnough 434, KVKTechRunning 417, 4 bad parameter, 8 refused,
    // GsGemNotEnough 111 (gem completion). seckill = 263 Seckill (start and complete at once, gems for CostTime).
    public (int Code,TechNode? Node) TechUpgrade(long character,int type,bool seckill=false)
    {
        const string api="ApiKVKTechniqueUpgradeReq";
        if(!CrystalActive(character))return Refuse(api,8,"crystal-season-inactive",type);
        if(seckill && (!Settings.Crystal.Seckill || LocalSpeedupRuntime.Pricing is null))return Refuse(api,8,"crystal-seckill-disabled",type);
        CompleteDueTech(character);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        var node=Node(db,tx,character,type)??new(type,0,0,0);
        if(!_crystalTech.TryGetValue((type,node.Level+1),out var row))
            return Refuse(api,4,KnownTechType(type)?"crystal-tech-max-level":"crystal-tech-unknown-type",type,"level="+node.Level.ToString(CultureInfo.InvariantCulture));
        if(Scalar(db,tx,"SELECT EXISTS(SELECT 1 FROM local_crystal_tech WHERE character_id=$1 AND total_ms>0)",character) is true)
            return Refuse(api,417,"crystal-research-slot-busy",type); // one research slot
        var building=BuildingLevel(db,tx,character,CrystalTechType);
        if(building<row["BuildLevel"].GetInt32())
            return Refuse(api,432,"crystal-tech-building-level",type,$"building={building} need={row["BuildLevel"].GetInt32()}");
        for(var i=1;i<=4;i++)
            if(row[$"PreType{i}"].GetInt32() is var pt and >0 && (Node(db,tx,character,pt)?.Level??0)<row[$"PreLevel{i}"].GetInt32())
                return Refuse(api,432,"crystal-tech-prerequisite",type,$"pre={pt}:{row[$"PreLevel{i}"].GetInt32()}");
        // Client (UIObjectKvkS4CrystalResearchRequestPage): need = Crystal - GetBuffValueById(16006) x Crystal, compared
        // unrounded with the whole balance; the server charges the whole units ceil(need).
        var discount=CrystalBuffEntries(db,tx,character).Where(e=>e.BuffType==CrystalResearchCostBuff).Sum(e=>e.Value);
        var cost=(long)Math.Ceiling(row["Crystal"].GetInt64()*(1-Math.Clamp(discount,0,1))-1e-9);var now=NowMs;
        var balance=Crystal(db,tx,character);
        if(balance<cost)return Refuse(api,434,"crystal-not-enough",type,$"need={cost} have={balance}");
        var total=TechDurationMs(row);
        long gems=0;
        if(seckill)
        {
            gems=LocalSpeedupRuntime.Pricing!.Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,row["CostTime"].GetInt64());
            if(!LocalInstantConstruction.CanPay(db,tx,character,gems))return Refuse(api,111,"crystal-seckill-gems-not-enough",type,$"gems={gems}");
            LocalInstantConstruction.Pay(db,tx,character,gems,"crystal-tech-"+type.ToString(CultureInfo.InvariantCulture)+"-"+(node.Level+1).ToString(CultureInfo.InvariantCulture));
        }
        AddCrystal(db,tx,character,-cost,now);
        if(seckill)
        {
            Exec(db,tx,"""
                INSERT INTO local_crystal_tech(character_id,type,level,start_ms,total_ms,paid) VALUES($1,$2,$3,0,0,0)
                ON CONFLICT(character_id,type) DO UPDATE SET level=EXCLUDED.level,start_ms=0,total_ms=0,paid=0
                """,character,type,node.Level+1);
            Op(db,tx,character,"tech-seckill",new{Type=type,Level=node.Level+1,Crystal=cost,Gems=gems,TotalMs=total},now);
            tx.Commit();return(1,new(type,node.Level+1,0,0));
        }
        Exec(db,tx,"""
            INSERT INTO local_crystal_tech(character_id,type,level,start_ms,total_ms,paid) VALUES($1,$2,$3,$4,$5,$6)
            ON CONFLICT(character_id,type) DO UPDATE SET start_ms=EXCLUDED.start_ms,total_ms=EXCLUDED.total_ms,paid=EXCLUDED.paid
            """,character,type,node.Level,now,total,cost);
        Op(db,tx,character,"tech-start",new{Type=type,Level=node.Level+1,Crystal=cost,CostBuff=discount,TotalMs=total,Settings.Crystal.TestDurationFactor},now);
        tx.Commit();return(1,new(type,node.Level,now,total));
    }
    // 270 after the deadline: level +1. Idempotent when the research was already completed (lazily or by an earlier 270).
    public (int Code,TechNode? Node) TechEnd(long character,int type)
    {
        const string api="ApiKVKTechniqueEndReq";
        if(!CrystalActive(character))return Refuse(api,8,"crystal-season-inactive",type);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var node=Node(db,tx,character,type);var now=NowMs;
        if(node is null)return Refuse(api,4,"crystal-tech-not-researched",type);
        if(node.TotalMs<=0)
        {
            tx.Commit();
            return node.Level>0?(1,node):Refuse(api,4,"crystal-tech-not-running",type);
        }
        if(node.StartMs+node.TotalMs>now)return Refuse(api,417,"crystal-research-not-due",type,$"leftMs={node.StartMs+node.TotalMs-now}");
        Exec(db,tx,"UPDATE local_crystal_tech SET level=level+1,start_ms=0,total_ms=0,paid=0 WHERE character_id=$1 AND type=$2",character,type);
        Op(db,tx,character,"tech-end",new{Type=type,Level=node.Level+1},now);
        tx.Commit();return(1,new(type,node.Level+1,0,0));
    }
    // 267: completes the running research at once for gems = local-seckill-v1 price of the remaining seconds.
    public (int Code,TechNode? Node,long Gems) TechSeckill(long character,int type)
    {
        const string api="ApiKVKTechniqueSeckillReq";
        (int,TechNode?,long) No(int code,string reason,string? extra=null){Refuse(api,code,reason,type,extra);return(code,null,0);}
        if(!CrystalActive(character))return No(8,"crystal-season-inactive");
        if(!Settings.Crystal.Seckill || LocalSpeedupRuntime.Pricing is not { } pricing)return No(8,"crystal-seckill-disabled");
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Exec(db,tx,"SELECT id FROM characters WHERE id=$1 FOR UPDATE",character);
        var node=Node(db,tx,character,type);var now=NowMs;
        if(node is null || node.TotalMs<=0)return No(4,"crystal-tech-not-running");
        var leftS=(long)Math.Ceiling(Math.Max(0,node.StartMs+node.TotalMs-now)/1000.0);
        var gems=pricing.Price(LocalSeckillPricing.TypeSpeedup,LocalSeckillPricing.SubTypeSpeedupCommon,leftS);
        if(!LocalInstantConstruction.CanPay(db,tx,character,gems))return No(111,"crystal-seckill-gems-not-enough",$"gems={gems}");
        LocalInstantConstruction.Pay(db,tx,character,gems,"crystal-tech-"+type.ToString(CultureInfo.InvariantCulture)+"-"+(node.Level+1).ToString(CultureInfo.InvariantCulture));
        Exec(db,tx,"UPDATE local_crystal_tech SET level=level+1,start_ms=0,total_ms=0,paid=0 WHERE character_id=$1 AND type=$2",character,type);
        Op(db,tx,character,"tech-seckill",new{Type=type,Level=node.Level+1,Gems=gems,LeftS=leftS},now);
        tx.Commit();return(1,new(type,node.Level+1,0,0),gems);
    }
    // Own rule: cancelling a running research refunds the full crystal cost.
    public (int Code,TechNode? Node) TechCancel(long character,int type)
    {
        const string api="ApiKVKTechniqueCancelProgReq";
        if(!CrystalActive(character))return Refuse(api,8,"crystal-season-inactive",type);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        var node=Node(db,tx,character,type);var now=NowMs;
        if(node is null || node.TotalMs<=0)return Refuse(api,4,"crystal-tech-not-running",type);
        var paid=Scalar(db,tx,"SELECT paid FROM local_crystal_tech WHERE character_id=$1 AND type=$2",character,type) as long? ?? 0;
        Exec(db,tx,"UPDATE local_crystal_tech SET start_ms=0,total_ms=0,paid=0 WHERE character_id=$1 AND type=$2",character,type);
        if(paid>0)AddCrystal(db,tx,character,paid,now);
        Op(db,tx,character,"tech-cancel",new{Type=type,Refund=paid},now);
        tx.Commit();return(1,node with{StartMs=0,TotalMs=0});
    }
    // ---- crystal technology buffs (source "kvktechnique", buffcount_BuffSource 26) ------------------------------
    // Completed levels give BuffType/BuffValue (+BuffType2/BuffValue2) of their technique_crystaltechnique row while
    // the season runs. Buff ids without a buffcount_BuffCount row (7005, 14014, 16004, 16007 in schema 105) are
    // not sent and not applied: their effect is unknown.
    public const string CrystalBuffSource="kvktechnique";
    public const int CrystalResearchCostBuff=16006; // BuffData.CrystalResearch_Cost_Buff
    private Dictionary<int,int> _buffOps=new();
    public IEnumerable<LocalBuffEntry> CrystalBuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(!Settings.Crystal.Enabled || _crystalTech.Count==0 || !CrystalActive(character))return [];
        if(Scalar(db,tx,"SELECT to_regclass('local_crystal_tech') IS NOT NULL") is not true)return [];
        var levels=new List<(int Type,int Level)>();
        using(var c=WorldObjectRegistry.Cmd(db,tx,"SELECT type,level FROM local_crystal_tech WHERE character_id=$1 AND level>0 ORDER BY type",character))
        using(var r=c.ExecuteReader())while(r.Read())levels.Add((r.GetInt32(0),r.GetInt32(1)));
        var list=new List<LocalBuffEntry>();
        foreach(var (type,level) in levels)
        {
            if(!_crystalTech.TryGetValue((type,level),out var row))continue;
            foreach(var (bt,bv) in new[]{("BuffType","BuffValue"),("BuffType2","BuffValue2")})
                if(row.TryGetValue(bt,out var t) && t.GetInt32() is var buff and >0 && row[bv].GetDouble() is var value && value!=0 && _buffOps.TryGetValue(buff,out var op))
                    list.Add(new LocalBuffEntry(buff,value,op,type,level,row["ID"].GetInt64()){Source=CrystalBuffSource});
        }
        return list;
    }
    public LocalBuffEntry[] CrystalBuffEntries(long character){using var db=_data.OpenConnection();return CrystalBuffEntries(db,null,character).ToArray();}
    // LocalBuffs source of the endgame: stronghold buffs (local-kvk-combat-v1) and crystal technology.
    public IEnumerable<LocalBuffEntry> AllBuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)=>
        BuffEntries(db,tx,character).ToArray().Concat(CrystalBuffEntries(db,tx,character));
    public bool KnownTechType(int type)=>_crystalTech.Keys.Any(k=>k.Type==type);
}
