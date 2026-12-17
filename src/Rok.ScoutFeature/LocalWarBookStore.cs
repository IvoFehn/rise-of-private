using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-warbooks-v1 (docs/local-rules/formation.md, "Kriegsbücher"): war books of a character
// (local_war_books, one SingleWarBook document per row), the pending refine result (rerand) and the daily
// purchases of the normal war-book shop (local_war_book_shop). Every command runs inside one commander
// transaction (LocalCommanderStore.ExecuteExternal): hero overlay (HeroInfo.Formation.WarBooks holds a copy of
// each worn book), shared item inventory (costs, recycling, shop) and the local_commander_ops ledger.
public sealed class LocalWarBookStore(string connection,LocalWarBookRules rules,LocalFormationRules formation,LocalCommanderStore commanders,
    Func<int,int>? random=null,Func<long>? now=null):IDisposable
{
    public static LocalWarBookStore? Current {get;set;}
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_war_books(
          character_id bigint NOT NULL REFERENCES characters(id),id text NOT NULL,cfg_id integer NOT NULL,seq bigint NOT NULL CHECK(seq>0),
          hero_id integer NOT NULL DEFAULT 0,locked boolean NOT NULL DEFAULT false,book jsonb NOT NULL,rerand jsonb,
          source text NOT NULL,revision text NOT NULL,created_ms bigint NOT NULL,updated_ms bigint NOT NULL,
          PRIMARY KEY(character_id,id),UNIQUE(character_id,seq));
        CREATE TABLE IF NOT EXISTS local_war_book_shop(
          character_id bigint NOT NULL REFERENCES characters(id),goods_id integer NOT NULL,day bigint NOT NULL,bought integer NOT NULL CHECK(bought>=0),
          revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,goods_id));
        """;
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);
    private readonly Func<int,int> _random=random??RandomNumberGenerator.GetInt32;
    private readonly Func<long> _now=now??(()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    public LocalWarBookRules Rules=>rules;
    public LocalFormationRules Formation=>formation;
    public LocalCommanderStore Commanders=>commanders;
    public Func<int,int> Random=>_random;
    public long NowMs=>_now();
    public void Dispose()=>_data.Dispose();
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519047)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }

    // ---------------------------------------------------------------- rows
    public sealed record Row(JsonObject Book,JsonObject? Rerand);
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);return c;}
    public static List<Row> All(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        var list=new List<Row>();
        using var c=Cmd(db,tx,"SELECT book::text,rerand::text FROM local_war_books WHERE character_id=$1 ORDER BY seq",character);
        using var r=c.ExecuteReader();
        while(r.Read())list.Add(new(JsonNode.Parse(r.GetString(0))!.AsObject(),r.IsDBNull(1)?null:JsonNode.Parse(r.GetString(1))!.AsObject()));
        return list;
    }
    public static Row? Get(NpgsqlConnection db,NpgsqlTransaction tx,long character,string id)
    {
        using var c=Cmd(db,tx,"SELECT book::text,rerand::text FROM local_war_books WHERE character_id=$1 AND id=$2 FOR UPDATE",character,id);
        using var r=c.ExecuteReader();
        return r.Read()?new(JsonNode.Parse(r.GetString(0))!.AsObject(),r.IsDBNull(1)?null:JsonNode.Parse(r.GetString(1))!.AsObject()):null;
    }
    public static long Count(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {using var c=Cmd(db,tx,"SELECT count(*) FROM local_war_books WHERE character_id=$1",character);return Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);}
    private static void Save(NpgsqlConnection db,NpgsqlTransaction tx,long character,JsonObject book,JsonObject? rerand,long now)
    {
        using var c=Cmd(db,tx,"UPDATE local_war_books SET book=$3::jsonb,rerand=$4::jsonb,hero_id=$5,locked=$6,updated_ms=$7 WHERE character_id=$1 AND id=$2",
            character,(string)book["Id"]!,book.ToJsonString(),(object?)rerand?.ToJsonString()??DBNull.Value,HeroOf(book),book["Lock"]?.GetValue<bool>()==true,now);
        if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned war book row changed");
    }
    public static int HeroOf(JsonObject book)=>book["HeroId"]?.GetValue<int>()??0;

    // A new war book of configuration cfg inside the caller's transaction (character row already locked by the caller).
    // formation_const StockLimit (2000) caps the books of one character (WarBookNumLimit 7028).
    public JsonObject Grant(NpgsqlConnection db,NpgsqlTransaction tx,long character,int cfg,string source,long now,bool exclusiveAffix=false)
    {
        if(!rules.IsWarBook(cfg))throw new InvalidDataException("Unknown war-book configuration "+cfg);
        if(Count(db,tx,character)>=rules.StockLimit)throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookNumLimit,"war-book-stock-limit");
        long seq;
        using(var c=Cmd(db,tx,"SELECT coalesce(max(seq),0)+1 FROM local_war_books WHERE character_id=$1",character))seq=Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);
        var book=exclusiveAffix?rules.CreateWithExclusiveAffix(cfg,seq,_random):rules.Create(cfg,seq,_random);
        using(var c=Cmd(db,tx,"""
            INSERT INTO local_war_books(character_id,id,cfg_id,seq,hero_id,locked,book,rerand,source,revision,created_ms,updated_ms)
            VALUES($1,$2,$3,$4,0,false,$5::jsonb,NULL,$6,$7,$8,$8)
            """,character,(string)book["Id"]!,cfg,seq,book.ToJsonString(),source,LocalWarBookRules.Revision,now))c.ExecuteNonQuery();
        return book;
    }

    // Explicit test allocation (New-TestDatabase -FixtureWarBooks): the listed configurations as new war books through the
    // regular draw (local-warbooks-v1), one commander ledger row; never a gameplay reward.
    // exclusiveAffix: every book carries at least one formation-bound affix (formation_affix Type 1), as the type-converter list
    // (HeroFormationHandler.GetExclusiveWarBooks) only shows such books.
    public LocalCommanderResult GrantTestBooks(long account,long character,string key,IReadOnlyList<int> configurations,bool exclusiveAffix=false)=>commanders.ExecuteExternal(account,character,key,
        "explicit-test-allocation",new JsonObject{["WarBooks"]=new JsonArray(configurations.Select(c=>(JsonNode)c).ToArray()),["Revision"]=LocalWarBookRules.Revision,
            ["Purpose"]="explicit-war-book-test-fixture"},op=>Result(configurations.Select(cfg=>Grant(op.Db,op.Tx,character,cfg,"explicit-test-allocation",op.Now,exclusiveAffix)).ToList()));

    // ---------------------------------------------------------------- reads
    public (List<JsonObject> Books,List<(string Id,JsonArray Buffs)> Rerands) List(long account,long character)
    {
        using var db=_data.OpenConnection();Owner(db,account,character);
        var rows=All(db,null,character);
        return(rows.Select(r=>r.Book).ToList(),rows.Where(r=>r.Rerand is not null).Select(r=>((string)r.Book["Id"]!,(JsonArray)r.Rerand!["Buffs"]!.DeepClone())).ToList());
    }
    public static long Day(long now)=>now/86_400_000;
    // Normal shop (WarBookNormalShopInfo): one goods entry per formation_warbook_normal_shop row, Count = purchases left today.
    public (List<(LocalWarBookRules.ShopGoods Goods,int Left)> Goods,long NextRefreshMs) Shop(long account,long character)
    {
        using var db=_data.OpenConnection();Owner(db,account,character);
        var day=Day(NowMs);var bought=Bought(db,null,character,day);
        return(rules.Shop.Select(g=>(g,Math.Max(0,g.LimitNum-bought.GetValueOrDefault(g.Id)))).ToList(),(day+1)*86_400_000);
    }
    private static Dictionary<int,int> Bought(NpgsqlConnection db,NpgsqlTransaction? tx,long character,long day)
    {
        var result=new Dictionary<int,int>();
        using var c=Cmd(db,tx,"SELECT goods_id,bought FROM local_war_book_shop WHERE character_id=$1 AND day=$2",character,day);
        using var r=c.ExecuteReader();while(r.Read())result[r.GetInt32(0)]=r.GetInt32(1);
        return result;
    }
    private static void Owner(NpgsqlConnection db,long account,long character)
    {
        using var c=Cmd(db,null,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account);
        if(c.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Character does not belong to the account");
    }

    // ---------------------------------------------------------------- commands (one commander transaction each)
    private static LocalCommanderDeniedException Denied(int code,string why)=>new(code,why);
    private static JsonArray Ids(IEnumerable<string> ids)=>new(ids.Select(i=>(JsonNode)i).ToArray());
    private static JsonArray WornIds(JsonObject hero)=>hero["Formation"]?["WarBooks"] is JsonArray worn
        ?new(worn.Select(w=>(JsonNode)(string)w!["WarBook"]!["Id"]!).ToArray()):[];
    private static void RequireHome(JsonObject hero,int code)
    {if(hero["State"] is { } s && s.GetValue<int>() is not (0 or 1))throw Denied(code,"hero-not-home");}
    // The worn copy inside HeroInfo.Formation.WarBooks follows every change of the book row.
    private static void SyncWorn(ILocalCommanderOperation op,JsonObject book)
    {
        var hero=HeroOf(book);if(hero==0 || op.PeekHero(hero) is null)return;
        var doc=op.Hero(hero);
        if(doc["Formation"]?["WarBooks"] is not JsonArray worn)return;
        foreach(var w in worn)if((string)w!["WarBook"]!["Id"]! == (string)book["Id"]!)w["WarBook"]=book.DeepClone();
    }
    // A worn book leaves its commander and that commander's archive slots (book converted to a new Id).
    public static void Unwear(JsonObject hero,string id)
    {
        RemoveWorn(hero,id);
        if(hero["Formation"]?["Archive"] is JsonArray archives)
            foreach(var a in archives.OfType<JsonObject>())
                if(a["Archive"] is JsonArray slots)
                    foreach(var s in slots.Where(s=>(string?)s?["WarBookId"]==id).ToArray())slots.Remove(s);
    }
    private static void RemoveWorn(JsonObject hero,string id)
    {
        if(hero["Formation"] is not JsonObject f || f["WarBooks"] is not JsonArray worn)return;
        var kept=worn.Where(w=>(string)w!["WarBook"]!["Id"]! != id).Select(w=>w!.DeepClone()).ToArray();
        if(kept.Length==0)f.Remove("WarBooks");else f["WarBooks"]=new JsonArray(kept);
    }
    private JsonObject Result(IEnumerable<JsonObject> changed,IEnumerable<string>? deleted=null,JsonObject? reply=null)
    {
        var ack=new JsonObject{["Books"]=new JsonArray(changed.GroupBy(b=>(string)b["Id"]!).Select(g=>(JsonNode)g.Last().DeepClone()).ToArray())};
        if(deleted is not null)ack["Deleted"]=Ids(deleted);
        if(reply is not null)ack["Reply"]=reply;
        return ack;
    }

    // ApiOnWarBooksReq (activate) / ApiSaveFormationArchive: formation of a commander with war books in its four slots.
    public LocalCommanderResult SetFormation(long account,long character,string key,int heroKvkState,int heroId,int formationId,
        IReadOnlyList<(int Slot,string WarBookId)> slots,bool activate)=>commanders.ExecuteExternal(account,character,key,activate?"hero-formation-set":"hero-formation-archive",
        new JsonObject{["HeroId"]=heroId,["Formation"]=formationId,["Slots"]=new JsonArray(slots.Select(s=>(JsonNode)new JsonObject{["Slot"]=s.Slot,["WarBookId"]=s.WarBookId}).ToArray()),
            ["FormationRevision"]=formation.Settings.Revision,["WarBookRevision"]=LocalWarBookRules.Revision,["HeroKvkState"]=heroKvkState},op=>
    {
        formation.RequireOpen(heroKvkState,op.BuildingLevel(formation.Settings.BuildingType));
        var hero=op.Hero(heroId);
        var before=WornIds(hero).Select(n=>(string)n!).ToHashSet(StringComparer.Ordinal);
        var changed=new Dictionary<string,JsonObject>(StringComparer.Ordinal);
        JsonObject Resolve(string id,int slot,int target)
        {
            var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
            var cfg=rules.Config(id);
            if(cfg.Type!=slot)throw Denied(LocalWarBookRules.WarBookCanNotSlot,"war-book-slot");
            if(!formation.SameClass(cfg.Formation,target))throw Denied(LocalWarBookRules.WarBookNotSuit,"war-book-formation");
            if(cfg.KvkStatus>heroKvkState)throw Denied(LocalFormationRules.KvkStatusLimit,"war-book-kvk-status");
            if(LocalCommanderRules.Int(hero,"Level")<cfg.HeroLevel)throw Denied(LocalFormationRules.FormationLevelLimit,"war-book-hero-level");
            if(!activate)return row.Book;
            var holder=HeroOf(row.Book);
            if(holder!=0 && holder!=heroId)
            {
                // Own rule: a book worn by another commander moves (client CheckFormationHasUsedByOtherHero asks first).
                var other=op.Hero(holder);RequireHome(other,LocalWarBookRules.OffHeroNotHome);RemoveWorn(other,id);
            }
            row.Book["HeroId"]=heroId;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);changed[id]=row.Book;
            return row.Book;
        }
        var ack=formation.Apply(hero,formationId,slots,activate,heroKvkState,Resolve);
        if(activate)
            foreach(var id in before.Where(id=>!changed.ContainsKey(id)))
                if(Get(op.Db,op.Tx,character,id) is { } off && HeroOf(off.Book)==heroId)
                {off.Book["HeroId"]=0;Save(op.Db,op.Tx,character,off.Book,off.Rerand,op.Now);changed[id]=off.Book;}
        var result=Result(changed.Values);
        foreach(var (k,v) in ack)result[k]=v?.DeepClone();
        return result;
    });

    // ApiUnFormationHeroReq: the commander leaves its formation; its worn books become free.
    public LocalCommanderResult RemoveFormation(long account,long character,string key,int heroKvkState,int heroId)=>commanders.ExecuteExternal(account,character,key,
        "hero-formation-remove",new JsonObject{["HeroId"]=heroId,["FormationRevision"]=formation.Settings.Revision,["WarBookRevision"]=LocalWarBookRules.Revision,
            ["HeroKvkState"]=heroKvkState},op=>
    {
        formation.RequireOpen(heroKvkState,op.BuildingLevel(formation.Settings.BuildingType));
        var hero=op.Hero(heroId);var worn=WornIds(hero).Select(n=>(string)n!).ToArray();
        var ack=formation.Remove(hero);
        var changed=new List<JsonObject>();
        foreach(var id in worn)
            if(Get(op.Db,op.Tx,character,id) is { } row){row.Book["HeroId"]=0;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);changed.Add(row.Book);}
        var result=Result(changed);foreach(var (k,v) in ack)result[k]=v?.DeepClone();
        return result;
    });

    // ApiOffWarBookReq {WarBookId, HeroId}: one book leaves its commander (proto 79: heroId = 0 locally on OK).
    public LocalCommanderResult Off(long account,long character,string key,int heroKvkState,int heroId,string id)=>commanders.ExecuteExternal(account,character,key,
        "war-book-off",new JsonObject{["HeroId"]=heroId,["WarBookId"]=id,["Revision"]=LocalWarBookRules.Revision},op=>
    {
        formation.RequireOpen(heroKvkState,op.BuildingLevel(formation.Settings.BuildingType));
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        if(HeroOf(row.Book)!=heroId || !op.HasHero(heroId))throw Denied(LocalWarBookRules.WarBookNotOnHero,"war-book-not-on-hero");
        var hero=op.Hero(heroId);RequireHome(hero,LocalWarBookRules.OffHeroNotHome);
        RemoveWorn(hero,id);row.Book["HeroId"]=0;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);
        return Result([row.Book]);
    });

    // ApiWarBooksSellReq: recycling (formation_recycle) of free, unlocked books; Preview only reports the loot.
    public LocalLoot[] SellPreview(long account,long character,IReadOnlyList<string> ids)
    {
        using var db=_data.OpenConnection();Owner(db,account,character);using var tx=db.BeginTransaction(System.Data.IsolationLevel.RepeatableRead);
        var loot=SellChecked(db,tx,character,ids);tx.Commit();return loot;
    }
    private LocalLoot[] SellChecked(NpgsqlConnection db,NpgsqlTransaction tx,long character,IReadOnlyList<string> ids)
    {
        if(ids.Count==0 || ids.Distinct(StringComparer.Ordinal).Count()!=ids.Count)throw Denied(LocalFormationRules.BadParam,"sell-ids");
        var loot=new List<LocalLoot>();
        foreach(var id in ids)
        {
            var row=Get(db,tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
            if(HeroOf(row.Book)!=0)throw Denied(LocalWarBookRules.CantSellEquipped,"war-book-worn");
            if(row.Book["Lock"]?.GetValue<bool>()==true)throw Denied(LocalWarBookRules.CantSellLocked,"war-book-locked");
            loot.AddRange(rules.RecycleLoot(row.Book));
        }
        return loot.GroupBy(l=>(l.Type,l.SubType)).Select(g=>new LocalLoot(g.Key.Type,g.Key.SubType,g.Sum(l=>l.Value))).OrderBy(l=>l.SubType).ToArray();
    }
    public LocalCommanderResult Sell(long account,long character,string key,IReadOnlyList<string> ids)=>commanders.ExecuteExternal(account,character,key,"war-book-sell",
        new JsonObject{["WarBookIds"]=Ids(ids),["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var loot=SellChecked(op.Db,op.Tx,character,ids);
        using(var c=Cmd(op.Db,op.Tx,"DELETE FROM local_war_books WHERE character_id=$1 AND id = ANY($2)",character,ids.ToArray()))
            if(c.ExecuteNonQuery()!=ids.Count)throw new InvalidDataException("Owned war books changed");
        foreach(var l in loot)op.ChangeItem(l.SubType,l.Value);
        return Result([],ids,new JsonObject{["Api"]="ApiWarBooksSellAck",["Loots"]=Loots(loot)});
    });
    public static JsonArray Loots(IEnumerable<LocalLoot> loot)=>new(loot.Select(l=>(JsonNode)new JsonObject{["Type"]=l.Type,["SubType"]=l.SubType,["Value"]=l.Value}).ToArray());

    // ApiWarBooksLockReq {Action, WarBooksId}: lock / unlock (locked books cannot be recycled).
    public LocalCommanderResult Lock(long account,long character,string key,bool action,IReadOnlyList<string> ids)=>commanders.ExecuteExternal(account,character,key,
        "war-book-lock",new JsonObject{["Action"]=action,["WarBookIds"]=Ids(ids),["Revision"]=LocalWarBookRules.Revision},op=>
    {
        if(ids.Count==0)throw Denied(LocalFormationRules.BadParam,"lock-ids");
        var changed=new List<JsonObject>();
        foreach(var id in ids.Distinct(StringComparer.Ordinal))
        {
            var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
            row.Book["Lock"]=action;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);SyncWorn(op,row.Book);changed.Add(row.Book);
        }
        return Result(changed);
    });

    // ApiSelectWarBookReq {Ids}: marks books as seen (SingleWarBook.IsSelected, client SetWarBookSelectedStatus).
    public LocalCommanderResult Select(long account,long character,string key,IReadOnlyList<string> ids)=>commanders.ExecuteExternal(account,character,key,
        "war-book-select",new JsonObject{["WarBookIds"]=Ids(ids),["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var changed=new List<JsonObject>();
        foreach(var id in ids.Distinct(StringComparer.Ordinal))
        {
            var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
            row.Book["IsSelected"]=true;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);SyncWorn(op,row.Book);changed.Add(row.Book);
        }
        return Result(changed);
    });

    // ApiReRandWarBookReq {WarBookId, GiveUp}: refine (re-roll the unlocked attributes) into a pending result
    // (ReRandWBs); GiveUp drops an existing pending result first. The book's attributes change only on ApiReplaceWarBookBuffReq.
    public LocalCommanderResult Reroll(long account,long character,string key,string id,bool giveUp)=>commanders.ExecuteExternal(account,character,key,
        "war-book-rerand",new JsonObject{["WarBookId"]=id,["GiveUp"]=giveUp,["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        if(row.Rerand is not null && !giveUp)throw Denied(LocalWarBookRules.AlreadyRerand,"pending-refine");
        var times=row.Book["RerandomTimes"]?.GetValue<int>()??0;
        if(times>=rules.RerandomLimit)throw Denied(LocalWarBookRules.RerandomTimeLimit,"refine-limit");
        var (item,count)=rules.RerollCost(row.Book);
        if(op.Item(item)<count)throw Denied(LocalCommanderRules.ItemNotEnough,"refine-items");
        op.ChangeItem(item,-count);
        var (buffs,buffIds)=rules.Reroll(row.Book,_random);
        row.Book["RerandomTimes"]=times+1;
        Save(op.Db,op.Tx,character,row.Book,new JsonObject{["Buffs"]=buffs.DeepClone(),["BuffIds"]=buffIds},op.Now);SyncWorn(op,row.Book);
        // No WarBooksUpdateNtf: the callback (proto 109) counts rerandomTimes + 1 itself.
        return Result([],null,new JsonObject{["Api"]="ApiReRandWarBookAck",["Wbbs"]=buffs,["LittleGuarantee"]=0,["BigGuarantee"]=0,
            ["Cost"]=new JsonObject{["Item"]=item,["Count"]=count}});
    });
    // ApiReplaceWarBookBuffReq {WarBookId, IsReplace}: take (true) or drop (false) the pending refine result.
    public LocalCommanderResult Replace(long account,long character,string key,string id,bool replace)=>commanders.ExecuteExternal(account,character,key,
        "war-book-replace",new JsonObject{["WarBookId"]=id,["IsReplace"]=replace,["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        if(row.Rerand is null)throw Denied(LocalWarBookRules.WarBookNotFound,"no-pending-refine");
        if(replace){row.Book["Buffs"]=row.Rerand["Buffs"]!.DeepClone();row.Book["BuffIds"]=row.Rerand["BuffIds"]!.DeepClone();}
        Save(op.Db,op.Tx,character,row.Book,null,op.Now);SyncWorn(op,row.Book);
        return Result(replace?[row.Book]:[],null,new JsonObject{["Api"]="ApiReplaceWarBookBuffAck"});
    });
    // ApiWarBookLockAttrReq {WarBookId, LockAttr0..2}: attribute locks for the next refine (at most two, WarBookAttrLimit).
    public LocalCommanderResult LockAttributes(long account,long character,string key,string id,bool[] locks)=>commanders.ExecuteExternal(account,character,key,
        "war-book-lock-attr",new JsonObject{["WarBookId"]=id,["Locks"]=new JsonArray(locks.Select(l=>(JsonNode)l).ToArray()),["Revision"]=LocalWarBookRules.Revision},op=>
    {
        if(locks.Length!=LocalWarBookRules.AttributeSlots || locks.Count(l=>l)>=LocalWarBookRules.AttributeSlots)throw Denied(LocalWarBookRules.AttrLimit,"attribute-locks");
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        for(var i=0;i<locks.Length;i++)row.Book["LockAttr"+i]=locks[i];
        // Proto 113 drops the pending refine result on OK.
        Save(op.Db,op.Tx,character,row.Book,null,op.Now);SyncWorn(op,row.Book);
        return Result([row.Book]);
    });
    // ApiResetWarBookRerandTimesReq {WarBookId}: refine counter back to 0 for one item 60033 (client GetRecastItemId).
    public LocalCommanderResult ResetRerolls(long account,long character,string key,string id)=>commanders.ExecuteExternal(account,character,key,
        "war-book-rerand-reset",new JsonObject{["WarBookId"]=id,["Item"]=LocalWarBookRules.RecastItem,["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        if((row.Book["RerandomTimes"]?.GetValue<int>()??0)==0)throw Denied(LocalFormationRules.BadParam,"nothing-to-reset");
        if(op.Item(LocalWarBookRules.RecastItem)<1)throw Denied(LocalCommanderRules.ItemNotEnough,"recast-item");
        op.ChangeItem(LocalWarBookRules.RecastItem,-1);
        row.Book["RerandomTimes"]=0;Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);SyncWorn(op,row.Book);
        return Result([row.Book]);
    });

    // ---------------------------------------------------------------- local-warbook-upgrades-v1
    // A worn book can be changed only while its commander is at home (client IsHeroOut -> LC_FORMATION_ENCHANT_NOTINCITY).
    private static void RequireHolderHome(ILocalCommanderOperation op,JsonObject book,int code)
    {var hero=HeroOf(book);if(hero!=0 && op.PeekHero(hero) is not null)RequireHome(op.Hero(hero),code);}

    // ApiWarBookAddAffixReq {WarBookId, ItemId (string)} (HeroFormationHandler proto 108, CommAck): engrave one inscription
    // item (OpType 71); its affix replaces all inscriptions of the book; item -1.
    public LocalCommanderResult Engrave(long account,long character,string key,string id,int item)=>commanders.ExecuteExternal(account,character,key,
        "war-book-engrave",new JsonObject{["WarBookId"]=id,["ItemId"]=item,["Revision"]=LocalWarBookRules.UpgradeRevision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        var affix=rules.EngraveAffix(row.Book,item);
        RequireHolderHome(op,row.Book,LocalWarBookRules.HeroNotHome);
        if(op.Item(item)<1)throw Denied(LocalCommanderRules.ItemNotEnough,"inscription-item");
        op.ChangeItem(item,-1);
        row.Book["Affixs"]=new JsonArray(affix);
        Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);SyncWorn(op,row.Book);
        return Result([row.Book]);
    });

    // ApiWarBookSmeltReq {WarBookId, AttrIndex 0..2} (proto 109, expects ApiWarBookSmeltAck{WarBook}): sharpen one attribute
    // for Smelt_Item_Id (60036) x Smelt_Item_Value (1).
    public LocalCommanderResult Sharpen(long account,long character,string key,string id,int index)=>commanders.ExecuteExternal(account,character,key,
        "war-book-sharpen",new JsonObject{["WarBookId"]=id,["AttrIndex"]=index,["Revision"]=LocalWarBookRules.UpgradeRevision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        var value=rules.SharpenedValue(row.Book,index);
        RequireHolderHome(op,row.Book,LocalWarBookRules.HeroNotHome);
        if(op.Item(rules.SmeltItem)<rules.SmeltCount)throw Denied(LocalCommanderRules.ItemNotEnough,"sharpen-item");
        op.ChangeItem(rules.SmeltItem,-rules.SmeltCount);
        row.Book["Buffs"]![index]!["Val"]=value;
        Save(op.Db,op.Tx,character,row.Book,row.Rerand,op.Now);SyncWorn(op,row.Book);
        return Result([row.Book],null,new JsonObject{["Api"]="ApiWarBookSmeltAck",["WarBook"]=row.Book.DeepClone()});
    });

    // ApiWarBookTransFormationReq {WarBookId, Formation} (proto 157, expects ApiWarBookTransFormationAck{WarBook}): a legendary
    // book becomes the same slot of another formation. The book gets a new Id (the client reads cfgId from it): the old Id is
    // deleted (ApiWarBooksDelNtf), the new one added (ApiWarBooksUpdateNtf). Attributes, ordinary inscriptions, locks and the
    // refine counter stay; formation-bound inscriptions follow the formation; a pending refine result is dropped; a worn book
    // leaves its commander (who must be at home) and its archive slots.
    public LocalCommanderResult ConvertFormation(long account,long character,string key,string id,int formationId)=>commanders.ExecuteExternal(account,character,key,
        "war-book-convert",new JsonObject{["WarBookId"]=id,["Formation"]=formationId,["Revision"]=LocalWarBookRules.UpgradeRevision},op=>
    {
        var row=Get(op.Db,op.Tx,character,id)??throw Denied(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        var (target,item,count)=rules.ConvertTarget(row.Book,formationId,formation);
        var affixes=new JsonArray((row.Book["Affixs"] as JsonArray??[]).Select(a=>(JsonNode)rules.ConvertAffix(a!.GetValue<int>(),formationId)).ToArray());
        var holder=HeroOf(row.Book);
        if(holder!=0 && op.PeekHero(holder) is not null)
        {
            var hero=op.Hero(holder);RequireHome(hero,LocalWarBookRules.OffHeroNotHome);RemoveWorn(hero,id);
            if(hero["Formation"]?["Archive"] is JsonArray archives)
                foreach(var a in archives.OfType<JsonObject>())
                    if(a["Archive"] is JsonArray slots)
                        foreach(var s in slots.Where(s=>(string?)s?["WarBookId"]==id).ToArray())slots.Remove(s);
        }
        if(op.Item(item)<count)throw Denied(LocalCommanderRules.ItemNotEnough,"convert-item");
        if(count>0)op.ChangeItem(item,-count);
        long seq;
        using(var c=Cmd(op.Db,op.Tx,"SELECT seq FROM local_war_books WHERE character_id=$1 AND id=$2",character,id))seq=System.Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);
        var book=row.Book.DeepClone().AsObject();
        book["Id"]=LocalWarBookRules.Key(target,seq);book["HeroId"]=0;book["Affixs"]=affixes;
        using(var c=Cmd(op.Db,op.Tx,"UPDATE local_war_books SET id=$3,cfg_id=$4,book=$5::jsonb,rerand=NULL,hero_id=0,updated_ms=$6 WHERE character_id=$1 AND id=$2",
            character,id,(string)book["Id"]!,target,book.ToJsonString(),op.Now))
            if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned war book row changed");
        return Result([book],[id],new JsonObject{["Api"]="ApiWarBookTransFormationAck",["WarBook"]=book.DeepClone()});
    });

    // ApiWarBookBuyReq {Kind, Id, Num}: normal shop (Kind = WBGoodsType.Normal 2) only; LimitNum per UTC day.
    public const int GoodsNormal=2;
    public LocalCommanderResult Buy(long account,long character,string key,int kind,int goodsId,int num)=>commanders.ExecuteExternal(account,character,key,
        "war-book-shop-buy",new JsonObject{["Kind"]=kind,["Id"]=goodsId,["Num"]=num,["Revision"]=LocalWarBookRules.Revision},op=>
    {
        var goods=kind==GoodsNormal?rules.Shop.FirstOrDefault(g=>g.Id==goodsId):null;
        if(goods is null)throw Denied(LocalWarBookRules.ShopNotFound,"shop-goods");
        if(num<1)throw Denied(LocalFormationRules.BadParam,"shop-num");
        var day=Day(op.Now);var bought=Bought(op.Db,op.Tx,character,day).GetValueOrDefault(goods.Id);
        if(bought+num>goods.LimitNum)throw Denied(LocalWarBookRules.ShopNumLimit,"shop-limit");
        var cost=checked(goods.CostCount*num*goods.Discount/100);
        if(op.Item(goods.CostItem)<cost)throw Denied(LocalWarBookRules.ShopItemNotEnough,"shop-cost");
        op.ChangeItem(goods.CostItem,-cost);op.ChangeItem(goods.ItemId,num);
        using(var c=Cmd(op.Db,op.Tx,"""
            INSERT INTO local_war_book_shop(character_id,goods_id,day,bought,revision,updated_ms) VALUES($1,$2,$3,$4,$5,$6)
            ON CONFLICT(character_id,goods_id) DO UPDATE SET bought=CASE WHEN local_war_book_shop.day=excluded.day THEN local_war_book_shop.bought+excluded.bought ELSE excluded.bought END,
              day=excluded.day,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,goods.Id,day,num,LocalWarBookRules.Revision,op.Now))c.ExecuteNonQuery();
        var result=Result([]);
        result["Goods"]=new JsonObject{["Id"]=goods.Id,["Left"]=goods.LimitNum-bought-num};
        return result;
    });
}
