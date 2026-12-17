using System.Text.Json;
using Npgsql;
using Rok.Persistence;

public sealed record LocalAllianceTechNode(int Type,int Level,long Points,long Start,long End);
public sealed record LocalAllianceTechInfo(LocalAllianceTechNode[] Nodes,int Recommend,int RecommendType,int GemDonations,long CdFullSeconds,long DailyPoints);
public sealed record LocalAllianceDonation(int Code,LocalAllianceTechNode? Node=null,long Points=0,long Fund=0,int Boom=1,bool GemsOrResources=false,
    int GemDonations=0,long CdFullSeconds=0,long DailyPoints=0);
public sealed record LocalAllianceResHistory(long Character,string Name,int EventType,int SubType,(int Type,long Value)[] Costs,long Created);
public sealed record LocalAllianceWarehouse(long Alliance,(int Type,long Value)[] Resources,(int Type,long Value)[] Speed,(int Type,long Value)[] Limits,LocalAllianceResHistory[] History);
public sealed record LocalAllianceGift(long Id,long Alliance,long Character,int GiftId,int GiftType,string PlayerName,int PackageId,string Title,string TabTitle,
    long Created,long? Opened,int ItemType,int ItemId,long ItemCount,int LevelPoint,int BoxPoint);
public sealed record LocalAllianceBigGift(long Id,long Alliance,long Character,int BoxType,long Created,long? Opened);
public sealed record LocalAllianceGiftState(long Alliance,int Level,long Progress,long LevelMax,long BoxProgress,long BoxMax);
public sealed record LocalAllianceGiftOpen(int Code,LocalAllianceGift[] Opened,long[] Expired,LocalRewardResource[] Resources,long ItemEventId);
public sealed record LocalAllianceBigOpen(int Code,long Id,LocalLoot[] Loots,LocalRewardResource[] Resources,long ItemEventId);
public sealed record LocalAllianceMailTarget(int Code,long Alliance=0,string Name="",string Abbr="",long[]? Members=null,int MaxTitleChars=0,int MaxBodyBytes=0);

// Hooks of other features into local-alliance-ext-v1 (null = feature off).
public static class LocalAllianceHooks
{
    // Fake payment (local-fake-payment-v1): character, delivered package, unique purchase key.
    public static Action<long,LocalIapPackage,string>? Purchased { get; set; }
    // Barbarian kills (LocalMarchService combat tick, once per won battle after the commit): character, barbarian level,
    // unique kill key (battle id) -> gifts created.
    public static Func<long,int,string,int>? BarbarianKilled { get; set; }
}

// Own rule local-alliance-ext-v1 (docs/local-rules/alliance.md): alliance technique (A3),
// warehouse/fund, alliance gifts (A4) and the alliance mail target. All mutations run
// under the alliance advisory lock; member notifications use the alliance event outbox.
public sealed partial class LocalAllianceStore
{
    public const int CodeDonateCd=348,CodeDonateLimit=1031,CodeNoGift=1026,CodeGiftExpired=1029,CodeAsResLacking=1035;
    public const string BuffSourceKey="alliance_technique";
    // Uniform integer in [0,max): critical rolls and gift draws (replaceable by tests).
    public Func<int,int> Random { get; set; }=System.Random.Shared.Next;
    // Item/resource booking of gift contents (LocalRewardGranter, kind local-reward-r1).
    public LocalRewardGranter? Rewards { get; set; }
    private LocalAllianceExtRules Ext=>Rules.Ext??throw new InvalidOperationException("local-alliance-ext-v1 is off");

    private void InstallExtension(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        Exec(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_alliance_techniques(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,type integer NOT NULL,
             level integer NOT NULL DEFAULT 0 CHECK(level>=0),points bigint NOT NULL DEFAULT 0 CHECK(points>=0),
             start_ms bigint NOT NULL DEFAULT 0,end_ms bigint NOT NULL DEFAULT 0,starter_id bigint,rule_revision text NOT NULL,
             PRIMARY KEY(alliance_id,type));
            CREATE TABLE IF NOT EXISTS local_alliance_tech_state(
             alliance_id bigint PRIMARY KEY REFERENCES local_alliances(id) ON DELETE CASCADE,recommend integer NOT NULL DEFAULT 0,recommend_type integer NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS local_alliance_donors(
             character_id bigint PRIMARY KEY REFERENCES characters(id),cd_full_s bigint NOT NULL DEFAULT 0,
             gem_day bigint NOT NULL DEFAULT 0,gem_count integer NOT NULL DEFAULT 0 CHECK(gem_count>=0),credits bigint NOT NULL DEFAULT 0 CHECK(credits>=0));
            CREATE TABLE IF NOT EXISTS local_alliance_donations(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             character_id bigint NOT NULL REFERENCES characters(id),type integer NOT NULL,level integer NOT NULL,
             kind integer NOT NULL CHECK(kind IN (1,2)),cost_kind text NOT NULL,cost bigint NOT NULL CHECK(cost>0),boom integer NOT NULL,
             points bigint NOT NULL,contribution bigint NOT NULL,fund bigint NOT NULL,created_ms bigint NOT NULL,rule_revision text NOT NULL);
            CREATE INDEX IF NOT EXISTS local_alliance_donations_alliance ON local_alliance_donations(alliance_id,created_ms);
            CREATE INDEX IF NOT EXISTS local_alliance_donations_character ON local_alliance_donations(character_id,created_ms);
            CREATE TABLE IF NOT EXISTS local_alliance_resources(
             alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,type integer NOT NULL CHECK(type IN (1,2,3,4,6)),
             amount bigint NOT NULL CHECK(amount>=0),settled_ms bigint NOT NULL,PRIMARY KEY(alliance_id,type));
            CREATE TABLE IF NOT EXISTS local_alliance_res_history(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             character_id bigint NOT NULL REFERENCES characters(id),event_type integer NOT NULL,sub_type integer NOT NULL,
             costs jsonb NOT NULL,created_ms bigint NOT NULL);
            CREATE TABLE IF NOT EXISTS local_alliance_gift_state(
             alliance_id bigint PRIMARY KEY REFERENCES local_alliances(id) ON DELETE CASCADE,level integer NOT NULL DEFAULT 1 CHECK(level>=1),
             progress bigint NOT NULL DEFAULT 0 CHECK(progress>=0),box_progress bigint NOT NULL DEFAULT 0 CHECK(box_progress>=0),
             box_round integer NOT NULL DEFAULT 0);
            CREATE TABLE IF NOT EXISTS local_alliance_gifts(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             character_id bigint NOT NULL REFERENCES characters(id),gift_id integer NOT NULL,gift_type integer NOT NULL,
             source text NOT NULL,source_key text NOT NULL,player_name text NOT NULL,package_id integer NOT NULL DEFAULT 0,
             title text NOT NULL DEFAULT '',tab_title text NOT NULL DEFAULT '',created_ms bigint NOT NULL,opened_ms bigint,
             item_type integer NOT NULL DEFAULT 0,item_id integer NOT NULL DEFAULT 0,item_count bigint NOT NULL DEFAULT 0,
             level_point integer NOT NULL DEFAULT 0,box_point integer NOT NULL DEFAULT 0,deleted_ms bigint,rule_revision text NOT NULL,
             UNIQUE(character_id,source,source_key));
            CREATE INDEX IF NOT EXISTS local_alliance_gifts_owner ON local_alliance_gifts(character_id,alliance_id,id);
            CREATE TABLE IF NOT EXISTS local_alliance_big_gifts(
             id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,alliance_id bigint NOT NULL REFERENCES local_alliances(id) ON DELETE CASCADE,
             character_id bigint NOT NULL REFERENCES characters(id),box_type integer NOT NULL,round integer NOT NULL,
             created_ms bigint NOT NULL,opened_ms bigint,loots jsonb,UNIQUE(alliance_id,character_id,round));
            """);
    }

    private T Locked<T>(Func<NpgsqlConnection,NpgsqlTransaction,long,T> action)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
        var result=action(db,tx,Now);tx.Commit();return result;
    }
    private static long DayIndex(long ms)=>LocalResetClock.Utc.DayIndex(ms);

    // ---------------- technique (A3) ----------------
    private static LocalAllianceTechNode[] Nodes(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        using var c=Cmd(db,tx,"SELECT type,level,points,start_ms,end_ms FROM local_alliance_techniques WHERE alliance_id=$1 ORDER BY type",alliance);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceTechNode>();
        while(r.Read())list.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt64(2),r.GetInt64(3),r.GetInt64(4)));
        return list.ToArray();
    }
    private static LocalAllianceTechNode Node(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance,int type)
        =>Nodes(db,tx,alliance).FirstOrDefault(n=>n.Type==type)??new(type,0,0,0,0);
    public LocalAllianceTechNode TechNode(long alliance,int type){using var db=_data.OpenConnection();return Node(db,null,alliance,type);}
    public LocalAllianceTechNode[] TechNodes(long alliance){CompleteDueTechniques();using var db=_data.OpenConnection();return Nodes(db,null,alliance);}

    private (long CdFull,int GemCount,long Credits) Donor(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        using var c=Cmd(db,tx,"SELECT cd_full_s,gem_day,gem_count,credits FROM local_alliance_donors WHERE character_id=$1",character);
        using var r=c.ExecuteReader();if(!r.Read())return(0,0,0);
        var full=r.GetInt64(0);if(full<=now/1000)full=0; // fully recovered (client: 0 = all chances)
        return(full,r.GetInt64(1)==DayIndex(now)?r.GetInt32(2):0,r.GetInt64(3));
    }
    private static long DailyPoints(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long now)
    {
        var start=LocalResetClock.Utc.DayStartMs(DayIndex(now));
        return (long)Scalar(db,tx,"SELECT coalesce(sum(contribution),0)::bigint FROM local_alliance_donations WHERE character_id=$1 AND created_ms>=$2",character,start)!;
    }
    public LocalAllianceTechInfo TechniqueInfo(long character)
    {
        CompleteDueTechniques();
        using var db=_data.OpenConnection();var now=Now;
        var alliance=AllianceOf(db,null,character);
        var nodes=alliance==0?[]:Nodes(db,null,alliance);
        int recommend=0,recommendType=0;
        if(alliance!=0)
            using(var c=Cmd(db,null,"SELECT recommend,recommend_type FROM local_alliance_tech_state WHERE alliance_id=$1",alliance))
            using(var r=c.ExecuteReader())if(r.Read()){recommend=r.GetInt32(0);recommendType=r.GetInt32(1);}
        var donor=Donor(db,null,character,now);
        return new(nodes,recommend,recommendType,donor.GemCount,donor.CdFull,DailyPoints(db,null,character,now));
    }
    private int Level(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance,int type)=>Node(db,tx,alliance,type).Level;
    private bool Unlocked(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance,LocalAllianceTechRow row)
        =>row.Pre.All(p=>Level(db,tx,alliance,p.Type)>=p.Level);
    private void UpsertNode(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,LocalAllianceTechNode n,long? starter=null)
        =>Exec(db,tx,"""
            INSERT INTO local_alliance_techniques(alliance_id,type,level,points,start_ms,end_ms,starter_id,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            ON CONFLICT(alliance_id,type) DO UPDATE SET level=$3,points=$4,start_ms=$5,end_ms=$6,starter_id=coalesce($7,local_alliance_techniques.starter_id)
            """,alliance,n.Type,n.Level,n.Points,n.Start,n.End,starter,Ext.Settings.Revision);

    // ApiAsTechDonateReq: one donation (kind 1 resources, 2 gems) to the next level of a technique.
    public LocalAllianceDonation Donate(long account,long character,int type,int level,int kind)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var ext=Ext;
            var member=Member(db,tx,character);
            if(member is null)return new LocalAllianceDonation(LocalAllianceCodes.NoAlliance);
            if(kind is not (1 or 2))return new(LocalAllianceCodes.BadParam);
            var node=Node(db,tx,member.Alliance,type);
            var row=ext.Row(type,node.Level+1);
            // Not donatable: stale level, maximum level, full progress, running research, locked.
            if(row is null || level!=node.Level || node.Points>=row.TechniquePoint || node.End>now || !Unlocked(db,tx,member.Alliance,row))
                return new(CodeDonateLimit);
            var donor=Donor(db,tx,character,now);var nowS=now/1000;var cdFull=donor.CdFull;var gemCount=donor.GemCount;
            string costKind;long cost;
            if(kind==1)
            {
                var full=Math.Max(cdFull,nowS);
                if(full-nowS>ext.DonateMaxCdSeconds-ext.DonateEachCdSeconds)return new(CodeDonateCd);
                costKind=new[]{"food","wood","stone","gold"}[row.DonateType-1];cost=row.DonateValue;
                if(Exec(db,tx,"UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3",character,costKind,cost)!=1)
                    return new(LocalAllianceCodes.GemsLacking);
                cdFull=full+ext.DonateEachCdSeconds;
            }
            else
            {
                costKind="gems";cost=ext.GemPrice(row,gemCount);
                if(!PayGems(db,tx,character,cost))return new(LocalAllianceCodes.GemsLacking);
                gemCount++;
            }
            var boom=ext.Settings.Critical?ext.Boom(Random(100)):1;
            var points=Math.Min(checked(row.GetTp*boom*ext.Settings.TechniquePointFactor),row.TechniquePoint-node.Points); // test aid factor 1 = original
            var contribution=checked(ext.DonatePoints*boom);var fund=ext.SoloFund;
            var after=node with{Points=node.Points+points};
            UpsertNode(db,tx,member.Alliance,after);
            Exec(db,tx,"""
                INSERT INTO local_alliance_donors(character_id,cd_full_s,gem_day,gem_count,credits) VALUES($1,$2,$3,$4,$5)
                ON CONFLICT(character_id) DO UPDATE SET cd_full_s=$2,gem_day=$3,gem_count=$4,credits=local_alliance_donors.credits+$5
                """,character,cdFull,DayIndex(now),gemCount,fund);
            var donation=(long)Scalar(db,tx,"INSERT INTO local_alliance_donations(alliance_id,character_id,type,level,kind,cost_kind,cost,boom,points,contribution,fund,created_ms,rule_revision) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13) RETURNING id",
                member.Alliance,character,type,row.Level,kind,costKind,cost,boom,points,contribution,fund,now,ext.Settings.Revision)!;
            if(kind==2)LocalProgressBus.Record(db,tx,character,"gems_spent",cost,"local_alliance_donation",donation.ToString(System.Globalization.CultureInfo.InvariantCulture));
            // Own rule: every donation also adds its individual credits to the alliance fund.
            AddResources(db,tx,member.Alliance,[(6,fund)],now);
            var members=MemberIds(db,tx,member.Alliance);
            Emit(db,tx,members,"as_res",member.Alliance,character,now);
            if(after.Points>=row.TechniquePoint)Emit(db,tx,members,"tech_full",member.Alliance,type,now);
            return new LocalAllianceDonation(LocalAllianceCodes.Ok,after,points,fund,boom,true,gemCount,cdFull,DailyPoints(db,tx,character,now));
        });

    // ApiAsTechniqueUpgradeReq: officers (permission Research) start the next level once donations are full.
    public LocalAllianceResult StartResearch(long account,long character,int type)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var ext=Ext;
            var (actor,code)=Officer(db,tx,character,0,LocalAllianceRules.Research);
            if(actor is null)return new LocalAllianceResult(code);
            var node=Node(db,tx,actor.Alliance,type);var row=ext.Row(type,node.Level+1);
            if(row is null || node.Points<row.TechniquePoint || !Unlocked(db,tx,actor.Alliance,row))return new(LocalAllianceCodes.ApiForbid);
            if(Nodes(db,tx,actor.Alliance).Any(n=>n.End>now))return new(LocalAllianceCodes.ApiForbid); // one research per alliance
            var stock=Settle(db,tx,actor.Alliance,now);
            // Test aid testCostFactor (default 1 = original costs).
            var costs=row.Costs.Select(c=>(c.Type,Value:ext.Settings.TechniqueCostFactor>=1?c.Value:(long)Math.Ceiling(c.Value*ext.Settings.TechniqueCostFactor))).ToArray();
            if(costs.Any(c=>stock.GetValueOrDefault(c.Type)<c.Value))return new(LocalAllianceCodes.GemsLacking);
            AddResources(db,tx,actor.Alliance,costs.Select(c=>(c.Type,-c.Value)).ToArray(),now);
            // CostTime seconds; the explicit test aid testDurationFactor (default 1) shortens it (at least 1 s).
            var duration=Math.Max(1000L,(long)Math.Ceiling(row.CostSeconds*1000d*ext.Settings.TechniqueDurationFactor));
            UpsertNode(db,tx,actor.Alliance,node with{Start=now,End=checked(now+duration)},character);
            Exec(db,tx,"INSERT INTO local_alliance_res_history(alliance_id,character_id,event_type,sub_type,costs,created_ms) VALUES($1,$2,4,$3,$4::jsonb,$5)",
                actor.Alliance,character,type,JsonSerializer.Serialize(costs.Select(c=>new[]{(long)c.Type,c.Value})),now);
            var members=MemberIds(db,tx,actor.Alliance);
            Emit(db,tx,members,"tech_node",actor.Alliance,type,now);
            Emit(db,tx,members,"as_res",actor.Alliance,character,now);
            Audit(db,tx,character,"local_alliance_tech_start",new{allianceId=actor.Alliance,type,level=row.Level,costs=costs.Select(c=>new[]{(long)c.Type,c.Value}),
                costFactor=ext.Settings.TechniqueCostFactor,revision=ext.Settings.Revision},now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    public LocalAllianceResult SetRecommend(long account,long character,int type,int recommendType)
        =>Mutate(account,character,(db,tx,now)=>
        {
            var (actor,code)=Officer(db,tx,character,0,LocalAllianceRules.Research);
            if(actor is null)return new LocalAllianceResult(code);
            if(type!=0 && !Ext.MaxLevel.ContainsKey(type))return new(LocalAllianceCodes.BadParam);
            Exec(db,tx,"INSERT INTO local_alliance_tech_state(alliance_id,recommend,recommend_type) VALUES($1,$2,$3) ON CONFLICT(alliance_id) DO UPDATE SET recommend=$2,recommend_type=$3",
                actor.Alliance,type,recommendType);
            Emit(db,tx,MemberIds(db,tx,actor.Alliance),"tech_recommend",actor.Alliance,type,now);
            return new(LocalAllianceCodes.Ok,actor.Alliance);
        });

    // Due researches complete lazily (every session's 300 ms delivery and every read).
    public int CompleteDueTechniques()
    {
        if(Rules.Ext is not {Settings.Technique:true})return 0;
        using var db=_data.OpenConnection();
        if(Scalar(db,null,"SELECT EXISTS(SELECT 1 FROM local_alliance_techniques WHERE end_ms>0 AND end_ms<=$1)",Now) is not true)return 0;
        return Locked((db2,tx,now)=>
        {
            var due=new List<(long Alliance,int Type,int Level,long Starter)>();
            using(var c=Cmd(db2,tx,"SELECT alliance_id,type,level,coalesce(starter_id,0) FROM local_alliance_techniques WHERE end_ms>0 AND end_ms<=$1 FOR UPDATE",now))
            using(var r=c.ExecuteReader())while(r.Read())due.Add((r.GetInt64(0),r.GetInt32(1),r.GetInt32(2),r.GetInt64(3)));
            foreach(var d in due)
            {
                Exec(db2,tx,"UPDATE local_alliance_techniques SET level=level+1,points=0,start_ms=0,end_ms=0 WHERE alliance_id=$1 AND type=$2",d.Alliance,d.Type);
                var members=MemberIds(db2,tx,d.Alliance);
                Emit(db2,tx,members,"tech_node",d.Alliance,d.Type,now);
                if(Ext.Settings.TechniqueBuffs)Emit(db2,tx,members,"tech_buff",d.Alliance,d.Type,now);
                // local-alliance-member-cap-v1: a member capacity level (buff 14001) raises MemberCntMax -> ApiAsProfileNtf.
                if(Rules.MemberCapGrows && Ext.Row(d.Type,d.Level+1) is {BuffType:LocalAllianceRules.MemberCapBuff})Emit(db2,tx,members,"profile",d.Alliance,d.Type,now);
                if(d.Starter>0)Audit(db2,tx,d.Starter,"local_alliance_tech_done",new{allianceId=d.Alliance,type=d.Type,level=d.Level+1},now);
            }
            return due.Count;
        });
    }

    // Completed alliance techniques of the character's alliance as LocalBuffs entries
    // (cumulative BuffValue of the completed level; buff types without original Op are skipped).
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        if(Rules.Ext is not {Settings.TechniqueBuffs:true} ext)return [];
        if(Scalar(db,tx,"SELECT to_regclass('public.local_alliance_techniques') IS NOT NULL") is not true)return [];
        var alliance=AllianceOf(db,tx,character);if(alliance==0)return [];
        var result=new List<LocalBuffEntry>();
        foreach(var n in Nodes(db,tx,alliance))
            if(n.Level>0 && ext.Row(n.Type,n.Level) is {BuffType:>0} row && ext.BuffOps.TryGetValue(row.BuffType,out var op))
                result.Add(new(row.BuffType,row.BuffValue,op,n.Type,n.Level,row.Id){Source=BuffSourceKey});
        return result;
    }
    public LocalBuffEntry[] BuffEntries(long character){using var db=_data.OpenConnection();return BuffEntries(db,null,character).ToArray();}

    public (long Character,long Points)[] DonationRanking(long alliance,long fromMs)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"""
            SELECT d.character_id,sum(d.contribution)::bigint FROM local_alliance_donations d JOIN local_alliance_members m ON m.character_id=d.character_id AND m.alliance_id=d.alliance_id
            WHERE d.alliance_id=$1 AND d.created_ms>=$2 GROUP BY d.character_id ORDER BY 2 DESC,1 LIMIT 100
            """,alliance,fromMs);
        using var r=c.ExecuteReader();var list=new List<(long,long)>();while(r.Read())list.Add((r.GetInt64(0),r.GetInt64(1)));return list.ToArray();
    }
    public long Credits(long character){using var db=_data.OpenConnection();return Donor(db,null,character,Now).Credits;}

    // ---------------- warehouse ----------------
    // Lazy accrual: own income per hour up to the original gather limits; Fund has no income/limit.
    private Dictionary<int,long> Settle(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long now)
    {
        var ext=Ext;var result=new Dictionary<int,long>();
        foreach(var type in LocalAllianceExtSettings.WarehouseTypes)
        {
            long amount,settled;
            using(var c=Cmd(db,tx,"SELECT amount,settled_ms FROM local_alliance_resources WHERE alliance_id=$1 AND type=$2 FOR UPDATE",alliance,type))
            using(var r=c.ExecuteReader())
                if(r.Read()){amount=r.GetInt64(0);settled=r.GetInt64(1);}
                else{amount=-1;settled=now;}
            if(amount<0)
            {
                amount=ext.Settings.InitialResources.GetValueOrDefault(type);
                Exec(db,tx,"INSERT INTO local_alliance_resources(alliance_id,type,amount,settled_ms) VALUES($1,$2,$3,$4)",alliance,type,amount,now);
            }
            else if(ext.Settings.IncomePerHour.GetValueOrDefault(type) is var income and >0 && now>settled)
            {
                var limit=ext.WarehouseLimits.GetValueOrDefault(type,long.MaxValue);
                var added=checked(income*(now-settled))/3_600_000;
                if(amount>=limit){settled=now;}
                else if(added>0){var next=Math.Min(limit,amount+added);settled=next>=limit?now:settled+added*3_600_000/income;amount=next;}
                Exec(db,tx,"UPDATE local_alliance_resources SET amount=$3,settled_ms=$4 WHERE alliance_id=$1 AND type=$2",alliance,type,amount,settled);
            }
            result[type]=amount;
        }
        return result;
    }
    private void AddResources(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,(int Type,long Delta)[] deltas,long now)
    {
        Settle(db,tx,alliance,now);
        foreach(var (type,delta) in deltas)
            if(Exec(db,tx,"UPDATE local_alliance_resources SET amount=amount+$3 WHERE alliance_id=$1 AND type=$2 AND amount+$3>=0",alliance,type,delta)!=1)
                throw new InvalidDataException("Alliance resource balance would turn negative");
    }
    public LocalAllianceWarehouse Warehouse(long alliance)
    {
        var ext=Ext;
        var stock=Locked((db,tx,now)=>Settle(db,tx,alliance,now));
        using var db=_data.OpenConnection();var history=new List<LocalAllianceResHistory>();
        using(var c=Cmd(db,null,"SELECT h.character_id,c.name,h.event_type,h.sub_type,h.costs::text,h.created_ms FROM local_alliance_res_history h JOIN characters c ON c.id=h.character_id WHERE h.alliance_id=$1 ORDER BY h.id DESC LIMIT 50",alliance))
        using(var r=c.ExecuteReader())
            while(r.Read())history.Add(new(r.GetInt64(0),r.GetString(1),r.GetInt32(2),r.GetInt32(3),
                JsonSerializer.Deserialize<long[][]>(r.GetString(4))!.Select(x=>((int)x[0],x[1])).ToArray(),r.GetInt64(5)));
        return new(alliance,stock.OrderBy(p=>p.Key).Select(p=>(p.Key,p.Value)).ToArray(),
            ext.Settings.IncomePerHour.Where(p=>p.Value>0).OrderBy(p=>p.Key).Select(p=>(p.Key,p.Value)).ToArray(),
            ext.WarehouseLimits.OrderBy(p=>p.Key).Select(p=>(p.Key,p.Value)).ToArray(),history.ToArray());
    }

    // ---------------- gifts (A4) ----------------
    private LocalAllianceGiftState GiftState(NpgsqlConnection db,NpgsqlTransaction? tx,long alliance)
    {
        int level=1;long progress=0,box=0;
        using(var c=Cmd(db,tx,"SELECT level,progress,box_progress FROM local_alliance_gift_state WHERE alliance_id=$1",alliance))
        using(var r=c.ExecuteReader())if(r.Read()){level=r.GetInt32(0);progress=r.GetInt64(1);box=r.GetInt64(2);}
        var row=Ext.GiftLevels[level];
        return new(alliance,level,progress,row.LevelMax,box,row.BoxMax);
    }
    public LocalAllianceGiftState GiftState(long alliance){using var db=_data.OpenConnection();return GiftState(db,null,alliance);}
    private const string GiftColumns="id,alliance_id,character_id,gift_id,gift_type,player_name,package_id,title,tab_title,created_ms,opened_ms,item_type,item_id,item_count,level_point,box_point";
    private static LocalAllianceGift ReadGift(NpgsqlDataReader r)=>new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt32(4),r.GetString(5),r.GetInt32(6),
        r.GetString(7),r.GetString(8),r.GetInt64(9),r.IsDBNull(10)?null:r.GetInt64(10),r.GetInt32(11),r.GetInt32(12),r.GetInt64(13),r.GetInt32(14),r.GetInt32(15));
    private static LocalAllianceGift[] Gifts(NpgsqlConnection db,NpgsqlTransaction? tx,string where,params object?[] args)
    {
        using var c=Cmd(db,tx,$"SELECT {GiftColumns} FROM local_alliance_gifts WHERE {where} ORDER BY id",args);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceGift>();while(r.Read())list.Add(ReadGift(r));return list.ToArray();
    }
    public LocalAllianceGift? Gift(long id){using var db=_data.OpenConnection();return Gifts(db,null,"id=$1",id).FirstOrDefault();}
    // Visible gifts: current alliance, not deleted, unopened ones only within their lifetime.
    public LocalAllianceGift[] MemberGifts(long character)
    {
        using var db=_data.OpenConnection();var alliance=AllianceOf(db,null,character);if(alliance==0)return [];
        return Gifts(db,null,"character_id=$1 AND alliance_id=$2 AND deleted_ms IS NULL AND (opened_ms IS NOT NULL OR created_ms>$3)",character,alliance,Now-LocalAllianceExtRules.GiftLifetimeMs);
    }
    public LocalAllianceBigGift[] BigGifts(long character)
    {
        using var db=_data.OpenConnection();var alliance=AllianceOf(db,null,character);if(alliance==0)return [];
        using var c=Cmd(db,null,"SELECT id,alliance_id,character_id,box_type,created_ms,opened_ms FROM local_alliance_big_gifts WHERE character_id=$1 AND alliance_id=$2 AND opened_ms IS NULL AND created_ms>$3 ORDER BY id",
            character,alliance,Now-LocalAllianceExtRules.GiftLifetimeMs);
        using var r=c.ExecuteReader();var list=new List<LocalAllianceBigGift>();
        while(r.Read())list.Add(new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt64(4),r.IsDBNull(5)?null:r.GetInt64(5)));
        return list.ToArray();
    }
    public LocalAllianceBigGift? BigGift(long id)
    {
        using var db=_data.OpenConnection();
        using var c=Cmd(db,null,"SELECT id,alliance_id,character_id,box_type,created_ms,opened_ms FROM local_alliance_big_gifts WHERE id=$1",id);
        using var r=c.ExecuteReader();return r.Read()?new(r.GetInt64(0),r.GetInt64(1),r.GetInt64(2),r.GetInt32(3),r.GetInt64(4),r.IsDBNull(5)?null:r.GetInt64(5)):null;
    }

    // Gifts of one source event for every member of the source character's alliance
    // (gift row = gift type at the alliance gift level). Idempotent per (member, source, key).
    public int GrantAllianceGifts(long sourceCharacter,int giftType,int count,string source,string key,int packageId=0,string title="",string tabTitle="",bool includeSource=true)
    {
        if(Rules.Ext is not {Settings.Gifts:true} ext || count<=0)return 0;
        if(!System.Text.RegularExpressions.Regex.IsMatch(source,"^[a-z0-9_-]{1,40}$") || key.Length is 0 or >200)throw new ArgumentException("Plain gift source and key required");
        return Locked((db,tx,now)=>
        {
            var member=Member(db,tx,sourceCharacter);if(member is null)return 0;
            var state=GiftState(db,tx,member.Alliance);
            var row=ext.GiftFor(giftType,state.Level)??throw new InvalidDataException("Unknown alliance gift type "+giftType);
            var name=ext.ShowGiftPlayer?(string)(Scalar(db,tx,"SELECT name FROM characters WHERE id=$1",sourceCharacter)??""):"";
            var created=0;
            foreach(var target in MemberIds(db,tx,member.Alliance).Where(m=>includeSource || m!=sourceCharacter))
                for(var n=0;n<count;n++)
                {
                    var id=Scalar(db,tx,"""
                        INSERT INTO local_alliance_gifts(alliance_id,character_id,gift_id,gift_type,source,source_key,player_name,package_id,title,tab_title,created_ms,rule_revision)
                        VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) ON CONFLICT(character_id,source,source_key) DO NOTHING RETURNING id
                        """,member.Alliance,target,row.Id,row.GiftType,source,key+"#"+n,name,packageId,title,tabTitle,now,ext.Settings.Revision) as long?;
                    if(id is long gift){Emit(db,tx,[target],"gift_new",member.Alliance,gift,now);created++;}
                }
            if(created>0)Audit(db,tx,sourceCharacter,"local_alliance_gift_create",new{allianceId=member.Alliance,giftType,giftId=row.Id,count,source,key,created},now);
            return created;
        });
    }
    // Purchase hook (local-fake-payment-v1): every {asgift,GiftType,n} of the package.
    public int OnPurchase(long character,LocalIapPackage package,string key)
    {
        if(Rules.Ext is not {Settings:{Gifts:true,GiftsFromFakePayment:true}} ext)return 0;
        static string S(Dictionary<string,JsonElement> row,string c)=>row.TryGetValue(c,out var v) && v.ValueKind==JsonValueKind.String?v.GetString()??"":"";
        return package.Content.Where(c=>c.Type==4).Sum(c=>GrantAllianceGifts(character,c.Id,checked((int)c.Count),"iap","iap:"+key+":"+c.Id,
            package.PackageId,S(package.Row,"Title"),S(package.Row,"Tab"),ext.Settings.GiftIncludeBuyer));
    }
    // Barbarian kill interface: configured barbarianGiftTypes[level] for the killer's alliance.
    public int OnBarbarianKilled(long character,int level,string key)
        =>Rules.Ext is {Settings.Gifts:true} ext && ext.Settings.BarbarianGiftTypes.TryGetValue(level,out var giftType)
            ?GrantAllianceGifts(character,giftType,1,"barbarian","barbarian:"+key):0;

    private LocalAllianceGachaEntry Draw(int gachaId)
    {
        var entries=Ext.Gacha[gachaId];var roll=Random(entries.Sum(e=>e.Odds));
        foreach(var e in entries){if(roll<e.Odds)return e;roll-=e.Odds;}
        return entries[^1];
    }
    // Opening adds the gift row's level and box points to the alliance (own rule); a full box
    // bar creates one big gift (GiftBoxType of the level) for every current member.
    private void AddGiftPoints(NpgsqlConnection db,NpgsqlTransaction tx,long alliance,long levelPoints,long boxPoints,long now)
    {
        var ext=Ext;
        Exec(db,tx,"INSERT INTO local_alliance_gift_state(alliance_id) VALUES($1) ON CONFLICT DO NOTHING",alliance);
        int level,round;long progress,box;
        using(var c=Cmd(db,tx,"SELECT level,progress,box_progress,box_round FROM local_alliance_gift_state WHERE alliance_id=$1 FOR UPDATE",alliance))
        using(var r=c.ExecuteReader()){r.Read();level=r.GetInt32(0);progress=r.GetInt64(1)+levelPoints;box=r.GetInt64(2)+boxPoints;round=r.GetInt32(3);}
        var members=MemberIds(db,tx,alliance);
        while(box>=ext.GiftLevels[level].BoxMax)
        {
            box-=ext.GiftLevels[level].BoxMax;round++;
            foreach(var m in members)
                if(Scalar(db,tx,"INSERT INTO local_alliance_big_gifts(alliance_id,character_id,box_type,round,created_ms) VALUES($1,$2,$3,$4,$5) ON CONFLICT DO NOTHING RETURNING id",
                    alliance,m,ext.GiftLevels[level].BoxType,round,now) is long big)Emit(db,tx,[m],"gift_big",alliance,big,now);
        }
        while(ext.GiftLevels.ContainsKey(level+1) && progress>=ext.GiftLevels[level].LevelMax){progress-=ext.GiftLevels[level].LevelMax;level++;}
        if(!ext.GiftLevels.ContainsKey(level+1))progress=Math.Min(progress,ext.GiftLevels[level].LevelMax);
        Exec(db,tx,"UPDATE local_alliance_gift_state SET level=$2,progress=$3,box_progress=$4,box_round=$5 WHERE alliance_id=$1",alliance,level,progress,box,round);
        Emit(db,tx,members,"gift_info",alliance,0,now);
    }

    // ApiAsOpenGiftReq: ids (empty = all openable). Each gift books its drawn content once.
    public LocalAllianceGiftOpen OpenGifts(long account,long character,IReadOnlyCollection<long> ids)
    {
        var ext=Ext;var rewards=Rewards??throw new InvalidOperationException("Alliance gift rewards require the reward granter");
        var alliance=AllianceOf(character);
        if(alliance==0)return new(LocalAllianceCodes.NoAlliance,[],[],[],0);
        var limit=Now-LocalAllianceExtRules.GiftLifetimeMs;
        LocalAllianceGift[] mine;
        using(var db=_data.OpenConnection())mine=Gifts(db,null,"character_id=$1 AND alliance_id=$2 AND opened_ms IS NULL AND deleted_ms IS NULL",character,alliance);
        var wanted=ids.Count==0?mine:mine.Where(g=>ids.Contains(g.Id)).ToArray();
        var expired=wanted.Where(g=>g.Created<=limit).Select(g=>g.Id).ToArray();
        var opened=new List<LocalAllianceGift>();var resources=new Dictionary<int,LocalRewardResource>();long itemEvent=0;
        foreach(var gift in wanted.Where(g=>g.Created>limit))
        {
            var row=ext.GiftsById[gift.GiftId];var drawn=Draw(row.GachaId);
            var loot=new LocalLoot(drawn.Type,drawn.ItemId,drawn.Count);
            var result=rewards.Grant(account,character,"alliance-gift","gift:"+gift.Id,[loot],null,(db,tx)=>
            {
                Scalar(db,tx,"SELECT pg_advisory_xact_lock($1)",MutationLock);
                if(Exec(db,tx,"UPDATE local_alliance_gifts SET opened_ms=$2,item_type=$3,item_id=$4,item_count=$5,level_point=$6,box_point=$7 WHERE id=$1 AND opened_ms IS NULL AND deleted_ms IS NULL AND alliance_id=$8",
                    gift.Id,Now,drawn.Type,drawn.ItemId,drawn.Count,row.LevelPoint,row.BoxPoint,alliance)!=1 ||
                   Scalar(db,tx,"SELECT alliance_id FROM local_alliance_members WHERE character_id=$1",character) as long? !=alliance)
                    throw new LocalRewardDenied("gift-not-openable");
                AddGiftPoints(db,tx,alliance,row.LevelPoint,row.BoxPoint,Now);
            },new{giftId=gift.Id,gift.GiftId,revision=ext.Settings.Revision});
            if(!result.Success || result.Replayed)continue;
            foreach(var r in result.Resources)resources[r.Type]=resources.TryGetValue(r.Type,out var old)?old with{After=r.After}:r;
            itemEvent=Math.Max(itemEvent,result.ItemEventId);
            if(Gift(gift.Id) is {} done)opened.Add(done);
        }
        return new(opened.Count>0 || expired.Length>0 || wanted.Length==0?LocalAllianceCodes.Ok:CodeNoGift,opened.ToArray(),expired,resources.Values.OrderBy(r=>r.Type).ToArray(),itemEvent);
    }
    // ApiAsOpenBigGiftReq (no id on the wire): the oldest unopened big gift; loot = own bigChestLoots of its box type.
    public LocalAllianceBigOpen OpenBigGift(long account,long character)
    {
        var ext=Ext;var rewards=Rewards??throw new InvalidOperationException("Alliance gift rewards require the reward granter");
        var big=BigGifts(character).FirstOrDefault();
        if(big is null)return new(CodeNoGift,0,[],[],0);
        var loots=ext.Settings.BigChestLoots[big.BoxType];
        var result=rewards.Grant(account,character,"alliance-big-gift","big:"+big.Id,loots,null,(db,tx)=>
        {
            if(Exec(db,tx,"UPDATE local_alliance_big_gifts SET opened_ms=$2,loots=$3::jsonb WHERE id=$1 AND opened_ms IS NULL",big.Id,Now,JsonSerializer.Serialize(loots))!=1)
                throw new LocalRewardDenied("big-gift-opened");
        },new{bigGiftId=big.Id,big.BoxType,revision=ext.Settings.Revision});
        if(!result.Success)return new(CodeNoGift,0,[],[],0);
        return new(LocalAllianceCodes.Ok,big.Id,loots,result.Resources,result.ItemEventId);
    }
    // ApiAsDeleteGiftReq: removes opened and expired gifts of the current alliance.
    public int DeleteGifts(long account,long character)
        =>Mutate(account,character,(db,tx,now)=>Exec(db,tx,
            "UPDATE local_alliance_gifts SET deleted_ms=$2 WHERE character_id=$1 AND deleted_ms IS NULL AND (opened_ms IS NOT NULL OR created_ms<=$3)",
            character,now,now-LocalAllianceExtRules.GiftLifetimeMs));

    // ---------------- alliance mail ----------------
    // "alliance_<id>": the sender must be a member of exactly that alliance with at least minRank.
    public LocalAllianceMailTarget MailTarget(long sender,long allianceId)
    {
        if(Rules.Ext is not {Settings.Mail:true} ext)return new(LocalAllianceCodes.ApiForbid);
        using var db=_data.OpenConnection();
        var member=Member(db,null,sender);
        if(member is null)return new(LocalAllianceCodes.NoAlliance);
        if(member.Alliance!=allianceId || LocalAllianceRules.Rank(member.Grade,member.Title)<ext.Settings.MailMinRank)return new(LocalAllianceCodes.NoPermission);
        var alliance=Alliance(db,null,allianceId)!;
        return new(LocalAllianceCodes.Ok,allianceId,alliance.Name,alliance.Abbr,Members(db,null,allianceId).Select(m=>m.Character).ToArray(),
            ext.Settings.MailMaxTitleChars,ext.Settings.MailMaxBodyBytes);
    }
}
