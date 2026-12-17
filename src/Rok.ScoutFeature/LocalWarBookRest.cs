using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-warbook-rest-v1 (formation.warBookRest, docs/local-rules/formation.md section 19). Client contracts
// (HeroFormationHandler 1.1.12.20, read only):
//  - Guarantee (P144/145/154/166/167): 4937 ApiFormationGuaranteeReq -> ApiFormationGuaranteeAck{GuaranteeTimes[{FormationId,
//    Times, BigTimes, Type}]} (Times = draws left to the small guarantee, client falls back to Little_Guarantee_Num 150);
//    4941 ApiFormationGuaranteeSelectReq {FormationId, Type 0/1} (FormationWishPopup, CommAck) -> ApiFormationGuaranteeNtf + CommAck.
//    1992 TransferInfo (typed 1993) / 1994 Transfer (typed 1995) exist only inside a Formation_Switch event: 1993 Code OK
//    without data, 1994 Code 8 (no transfer without that event).
//  - Type converter 4942 ApiWarBookTransTypeReq {WarBookId, ItemId 64000..64049 (items OpType 81), Type 1..4}
//    (UIObjectFormationShiftPopUp P3/0) -> items, (HeroUpdateNtf), WarBooksDelNtf{old}, WarBooksUpdateNtf{new},
//    ApiWarBookTransTypeAck{WarBook} (the popup looks the new book up by Id, so the update must come first).
// Own rules (documented): guarantee counters are stored per formation class and only change with draws of a war-book gacha
// (none in local-warbook-rest-v1, so they stay at 150/0); the wish Type is stored. The type converter needs a legendary book of
// the item's formation (formation_type_exchange Formation; item Type 5 = any slot, 1..4 = only books of that slot), a different
// target slot; the new configuration is the book's ID with the slot digit replaced (7 Q T FF VV A), or the variant-00 book of
// the same quality/formation/inscription count; attributes are drawn new from the new configuration's pools (they are slot
// specific), formation-bound inscriptions follow the new slot (same formation and kind), the other inscriptions are drawn
// new; lock, selection and the refine counter stay, a pending refine is dropped; a worn book leaves its commander (who must
// be at home) and its archive slots; item -1.
public sealed class LocalWarBookRest(LocalWarBookStore books,string connection)
{
    public const string Revision="local-warbook-rest-v1";
    public static LocalWarBookRest? Current {get;set;}
    public const int GuaranteeTransferForbidden=8;
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_war_book_guarantee(
          character_id bigint NOT NULL REFERENCES characters(id),formation_class integer NOT NULL,times integer NOT NULL,big_times integer NOT NULL,
          wish integer NOT NULL,revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,formation_class));
        CREATE TABLE IF NOT EXISTS local_war_book_gacha_event(
          character_id bigint NOT NULL REFERENCES characters(id),event_id text NOT NULL,cycle integer NOT NULL CHECK(cycle>=0),
          total_draws integer NOT NULL CHECK(total_draws>=0),formation integer NOT NULL,extras text NOT NULL,exchange_day text NOT NULL,
          exchanges integer NOT NULL CHECK(exchanges>=0),revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,event_id,cycle));
        """;
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519050)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    private static readonly HashSet<string> Reads=["ApiFormationGuaranteeReq","ApiFormationGuaranteeSelectReq","ApiFormationGuaranteeTransferInfoReq","ApiFormationGuaranteeTransferReq"];
    private static readonly HashSet<string> Commands=["ApiWarBookTransTypeReq"];
    public bool IsRead(string? api)=>api is not null && Reads.Contains(api);
    public bool IsCommand(string? api)=>api is not null && Commands.Contains(api);
    public LocalWarBookStore Books=>books;

    // Gem cost inside a commander transaction (own resources row, same transaction; ResNotEnough 110 when short).
    // Returns the balance after; the wire sends it as ApiResourceNtf Type 5 (ack "Gems").
    public static long SpendGems(ILocalCommanderOperation op,long amount,string source)
    {
        if(amount<=0)throw new InvalidDataException("Positive gem price required");
        long before;
        using(var c=new NpgsqlCommand("SELECT amount FROM resources WHERE character_id=$1 AND kind='gems' FOR UPDATE",op.Db,op.Tx))
        {c.Parameters.AddWithValue(op.Character);before=c.ExecuteScalar() as long? ?? throw new InvalidDataException("Owned gem balance required");}
        if(before<amount)throw new LocalCommanderDeniedException(LocalCommanderRules.ResourceNotEnough,"gems-insufficient");
        using(var c=new NpgsqlCommand("UPDATE resources SET amount=$3 WHERE character_id=$1 AND kind='gems' AND amount=$2",op.Db,op.Tx))
        {
            c.Parameters.AddWithValue(op.Character);c.Parameters.AddWithValue(before);c.Parameters.AddWithValue(before-amount);
            if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned gem balance changed");
        }
        LocalProgressBus.Record(op.Db,op.Tx,op.Character,"gems_spent",amount,source,Guid.NewGuid().ToString("N"),occurredMs:op.Now);
        return before-amount;
    }

    // ---------------------------------------------------------------- guarantee
    public int LittleGuarantee=>books.Rules.LittleGuarantee;
    private IEnumerable<LocalFormationRules.Row> Selectable=>books.Formation.Rows.Values.Where(r=>r.Id>0 && r.Show).OrderBy(r=>r.Id);
    public List<Dictionary<string,object?>> Guarantees(long character)
    {
        using var db=new NpgsqlConnection(connection);db.Open();
        var stored=new Dictionary<int,(int Times,int Big,int Wish)>();
        using(var c=new NpgsqlCommand("SELECT formation_class,times,big_times,wish FROM local_war_book_guarantee WHERE character_id=$1",db))
        {
            c.Parameters.AddWithValue(character);
            using var r=c.ExecuteReader();while(r.Read())stored[r.GetInt32(0)]=(r.GetInt32(1),r.GetInt32(2),r.GetInt32(3));
        }
        return Selectable.Select(f=>stored.TryGetValue(f.FormationClass,out var s)
            ?new Dictionary<string,object?>{["FormationId"]=f.Id,["Times"]=s.Times,["BigTimes"]=s.Big,["Type"]=s.Wish}
            :new Dictionary<string,object?>{["FormationId"]=f.Id,["Times"]=LittleGuarantee,["BigTimes"]=0,["Type"]=0}).ToList();
    }
    public void SelectWish(long character,int formation,int type,long now)
    {
        if(type is not (0 or 1) || !books.Formation.Rows.TryGetValue(formation,out var row) || row.Id<=0 || !row.Show)
            throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotFound,"guarantee-formation");
        using var db=new NpgsqlConnection(connection);db.Open();
        using var c=new NpgsqlCommand("""
            INSERT INTO local_war_book_guarantee(character_id,formation_class,times,big_times,wish,revision,updated_ms) VALUES($1,$2,$3,0,$4,$5,$6)
            ON CONFLICT(character_id,formation_class) DO UPDATE SET wish=excluded.wish,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,db);
        foreach(var v in new object[]{character,row.FormationClass,LittleGuarantee,type,Revision,now})c.Parameters.AddWithValue(v);
        c.ExecuteNonQuery();
    }
    public byte[] Read(LocalFormationWire wire,VersionedProtocolAdapter.GatewayFrame request,long account,long character,int heroKvkState)
    {
        var protocol=wire.Protocol;
        var f=request.Fields??new Dictionary<string,object?>();
        books.List(account,character); // ownership check
        switch(request.ApiName)
        {
            case "ApiFormationGuaranteeReq":
                return protocol.Frame("ApiFormationGuaranteeAck",new Dictionary<string,object?>{["GuaranteeTimes"]=Guarantees(character).Cast<object>().ToArray()});
            case "ApiFormationGuaranteeSelectReq":
                try
                {
                    var formation=f.TryGetValue("FormationId",out var id) && id is not null?Convert.ToInt32(id,CultureInfo.InvariantCulture):0;
                    var type=f.TryGetValue("Type",out var t) && t is not null?Convert.ToInt32(t,CultureInfo.InvariantCulture):0;
                    SelectWish(character,formation,type,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    return [..protocol.Frame("ApiFormationGuaranteeNtf",new Dictionary<string,object?>{["GuaranteeTimes"]=Guarantees(character).Cast<object>().ToArray()}),..wire.Ack(request.ApiId,1)];
                }
                catch(LocalCommanderDeniedException denied){return wire.Ack(request.ApiId,denied.Code);}
            case "ApiFormationGuaranteeTransferInfoReq":
                return protocol.Frame("ApiFormationGuaranteeTransferInfoAck",new Dictionary<string,object?>{["Code"]=1,["SourceFormationIds"]=Array.Empty<object>()});
            default:
                return protocol.Frame("ApiFormationGuaranteeTransferAck",new Dictionary<string,object?>{["Code"]=GuaranteeTransferForbidden});
        }
    }

    // ---------------------------------------------------------------- war-book gacha draws (guarantee counters)
    // Own rule (for the WarBookGacha event page, ApiWarBookGachaReq 5170, once an event template serves it): each draw costs one
    // compass 4274 (WarBookGachaHandler DrawItemID default) and yields one war book of the chosen formation (same FormationClass):
    // legendary 4.5 %, epic 16.7 %, otherwise elite (the hero-travel shares of gacha_GachaInfo type 4). Guarantee: Times counts
    // down from Little_Guarantee_Num (150) per draw; at 0 the draw is legendary and Times restarts; every legendary adds one
    // BigTimes; at Big_Guarantee_Num (10) with the wish on (Type 1) the formation's BigAffixItemId is added and BigTimes restarts.
    public const int GachaTicket=4274;
    public LocalCommanderResult DrawGacha(long account,long character,string key,int formation,int count)=>books.Commanders.ExecuteExternal(account,character,key,
        "war-book-gacha",new JsonObject{["Formation"]=formation,["Count"]=count,["Revision"]=Revision},op=>
    {
        if(count is not (1 or 10))throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"gacha-count");
        return DrawCore(op,character,formation,[],count,GachaTicket,LocalCommanderRules.ItemNotEnough);
    });
    // One gacha booking inside the caller's commander transaction. Legendary books always come from the core formation's
    // class; epic/elite books from the core or one of the extra formations (uniform over the selected classes; own rule for
    // the WarBookGacha page, gacha_GachaInfo type 10 only shows "core legendary / 5 extra epic lines").
    private JsonObject DrawCore(ILocalCommanderOperation op,long character,int formation,IReadOnlyList<int> extras,int count,int drawItem,int itemCode)
    {
        if(!books.Formation.Rows.TryGetValue(formation,out var row) || row.Id<=0 || !row.Show)throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotFound,"gacha-formation");
        if(op.Item(drawItem)<count)throw new LocalCommanderDeniedException(itemCode,"gacha-ticket");
        op.ChangeItem(drawItem,-count);
        var (times,big,wish)=LoadGuarantee(op.Db,op.Tx,character,row.FormationClass);
        LocalWarBookRules.Book[] Pool(int f)=>books.Rules.Books.Values.Where(b=>books.Formation.SameClass(b.Formation,f) && b.KvkStatus<=LocalHeroKvk.KvkState).ToArray();
        var core=Pool(formation);var lines=new[]{formation}.Concat(extras).Distinct().Select(Pool).Where(p=>p.Length>0).ToArray();
        var created=new List<JsonObject>();var extra=new JsonArray();
        for(var n=0;n<count;n++)
        {
            times--;
            var roll=books.Random(1000);
            var quality=times<=0||roll<45?5:roll<45+167?4:3;
            if(quality==5){times=books.Rules.LittleGuarantee;big++;}
            var pool=quality==5 || lines.Length==0?core:lines[books.Random(lines.Length)];
            var candidates=pool.Where(b=>b.Quality==quality).ToArray();
            if(candidates.Length==0)candidates=pool;
            var cfg=candidates[books.Random(candidates.Length)].Id;
            created.Add(books.Grant(op.Db,op.Tx,character,cfg,"war-book-gacha",op.Now));
            if(big>=books.Rules.BigGuarantee && wish==1 && LocalWarBookRest.BigAffixItem(books,formation) is int affixItem and >0)
            {op.ChangeItem(affixItem,1);extra.Add(new JsonObject{["Type"]=2,["SubType"]=affixItem,["Value"]=1});big=0;}
            else if(big>=books.Rules.BigGuarantee)big=books.Rules.BigGuarantee;
        }
        SaveGuarantee(op.Db,op.Tx,character,row.FormationClass,times,big,wish,op.Now);
        return new JsonObject{["Books"]=new JsonArray(created.Select(b=>(JsonNode)b.DeepClone()).ToArray()),["Loots"]=extra,["Times"]=times,["BigTimes"]=big};
    }

    // ---------------------------------------------------------------- WarBookGacha event page (local-event-gacha-v1 template war-book-gacha)
    // Per character, event and cycle: total draws, the selection (1 core + 5 extra formations) and today's gem exchanges.
    public sealed record GachaEventState(int TotalDraws,int Formation,int[] Extras,string ExchangeDay,int Exchanges);
    public const int GachaDrawLimitCode=9710,GachaSelectFirstCode=9711,GachaFormationCode=9712,GachaItemCode=9703,GachaExchangeLimitCode=9704,GachaExtras=5;
    private static GachaEventState LoadEvent(NpgsqlConnection db,NpgsqlTransaction? tx,long character,string eventId,int cycle,bool forUpdate)
    {
        using var c=new NpgsqlCommand("SELECT total_draws,formation,extras,exchange_day,exchanges FROM local_war_book_gacha_event WHERE character_id=$1 AND event_id=$2 AND cycle=$3"+
            (forUpdate?" FOR UPDATE":""),db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(eventId);c.Parameters.AddWithValue(cycle);
        using var r=c.ExecuteReader();
        if(!r.Read())return new(0,0,[],"",0);
        var extras=r.GetString(2).Split(',',StringSplitOptions.RemoveEmptyEntries).Select(v=>int.Parse(v,CultureInfo.InvariantCulture)).ToArray();
        return new(r.GetInt32(0),r.GetInt32(1),extras,r.GetString(3),r.GetInt32(4));
    }
    private static void SaveEvent(NpgsqlConnection db,NpgsqlTransaction tx,long character,string eventId,int cycle,GachaEventState s,long now)
    {
        using var c=new NpgsqlCommand("""
            INSERT INTO local_war_book_gacha_event(character_id,event_id,cycle,total_draws,formation,extras,exchange_day,exchanges,revision,updated_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            ON CONFLICT(character_id,event_id,cycle) DO UPDATE SET total_draws=excluded.total_draws,formation=excluded.formation,extras=excluded.extras,
              exchange_day=excluded.exchange_day,exchanges=excluded.exchanges,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,db,tx);
        foreach(var v in new object[]{character,eventId,cycle,s.TotalDraws,s.Formation,string.Join(",",s.Extras),s.ExchangeDay,s.Exchanges,Revision,now})c.Parameters.AddWithValue(v);
        c.ExecuteNonQuery();
    }
    public GachaEventState EventState(long character,string eventId,int cycle)
    {
        using var db=new NpgsqlConnection(connection);db.Open();
        return LoadEvent(db,null,character,eventId,cycle,false);
    }
    // Formations offered by the page: one per formation class (its lowest ID, as the client's
    // GetFormationTableCacheMinPerClassList / FixToMinFormation show and send them), formation_formation Show, ID > 0,
    // optionally restricted by the event's list.
    public IReadOnlyList<int> GachaFormations(IReadOnlyList<int> choice)=>Selectable.GroupBy(r=>r.FormationClass).Select(g=>g.Min(r=>r.Id)).Order()
        .Where(id=>choice.Count==0 || choice.Contains(id)).ToArray();
    // Own rule: until the player picks, the page starts with a preselection (first offered formation as core, the next five as
    // extras), so drawing never depends on the selection popup (restc-004 client test: the popup did not take a pick).
    public (int Formation,int[] Extras) GachaDefault(IReadOnlyList<int> choice)
    {
        var offered=GachaFormations(choice);
        return offered.Count<1+GachaExtras?(0,[]):(offered[0],offered.Skip(1).Take(GachaExtras).ToArray());
    }
    public GachaEventState WithDefault(GachaEventState s,IReadOnlyList<int> choice)
    {
        if(s.Formation>0 && s.Extras.Length>0)return s;
        var (f,e)=GachaDefault(choice);
        return s with{Formation=f,Extras=e};
    }
    public LocalCommanderResult EventSelect(long account,long character,string key,string eventId,int cycle,int formation,IReadOnlyList<int> extras,IReadOnlyList<int> choice)=>
        books.Commanders.ExecuteExternal(account,character,key,"war-book-gacha-select",new JsonObject{["Event"]=eventId,["Formation"]=formation,
            ["Extras"]=new JsonArray(extras.Select(e=>(JsonNode)e).ToArray()),["Revision"]=Revision},op=>
    {
        var allowed=GachaFormations(choice);
        if(!allowed.Contains(formation) || extras.Count!=GachaExtras || extras.Distinct().Count()!=GachaExtras || extras.Any(e=>e==formation || !allowed.Contains(e)))
            throw new LocalCommanderDeniedException(GachaFormationCode,"gacha-selection");
        var s=LoadEvent(op.Db,op.Tx,character,eventId,cycle,true);
        SaveEvent(op.Db,op.Tx,character,eventId,cycle,s with{Formation=formation,Extras=extras.ToArray()},op.Now);
        return new JsonObject{["Formation"]=formation};
    });
    public LocalCommanderResult EventDraw(long account,long character,string key,string eventId,int cycle,int count,int drawLimit,int drawItem,IReadOnlyList<int>? choice=null)=>
        books.Commanders.ExecuteExternal(account,character,key,"war-book-gacha-event",new JsonObject{["Event"]=eventId,["Count"]=count,["Revision"]=Revision},op=>
    {
        if(count is not (1 or 10))throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"gacha-count");
        var s=LoadEvent(op.Db,op.Tx,character,eventId,cycle,true);
        if(choice is not null)s=WithDefault(s,choice);
        if(s.Formation<=0 || s.Extras.Length==0)throw new LocalCommanderDeniedException(GachaSelectFirstCode,"gacha-select-first");
        if(s.TotalDraws+count>drawLimit)throw new LocalCommanderDeniedException(GachaDrawLimitCode,"gacha-draw-limit");
        var drawn=DrawCore(op,character,s.Formation,s.Extras,count,drawItem,GachaItemCode);
        SaveEvent(op.Db,op.Tx,character,eventId,cycle,s with{TotalDraws=s.TotalDraws+count},op.Now);
        drawn["TotalDraws"]=s.TotalDraws+count;
        return drawn;
    });
    public LocalCommanderResult EventExchange(long account,long character,string key,string eventId,int cycle,string day,int count,int perDay,long gemPerItem,int drawItem)=>
        books.Commanders.ExecuteExternal(account,character,key,"war-book-gacha-exchange",new JsonObject{["Event"]=eventId,["Count"]=count,["Revision"]=Revision},op=>
    {
        if(count<1 || count>perDay)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"gacha-exchange-count");
        var s=LoadEvent(op.Db,op.Tx,character,eventId,cycle,true);
        var used=s.ExchangeDay==day?s.Exchanges:0;
        if(used+count>perDay)throw new LocalCommanderDeniedException(GachaExchangeLimitCode,"gacha-exchange-limit");
        var gems=SpendGems(op,checked(gemPerItem*count),"war-book-gacha-exchange");
        op.ChangeItem(drawItem,count);
        SaveEvent(op.Db,op.Tx,character,eventId,cycle,s with{ExchangeDay=day,Exchanges=used+count},op.Now);
        return new JsonObject{["Gems"]=gems,["ExchangeLeft"]=perDay-used-count};
    });
    public static int BigAffixItem(LocalWarBookStore books,int formation)=>books.Formation.BigAffixItem.GetValueOrDefault(formation);
    private (int Times,int Big,int Wish) LoadGuarantee(NpgsqlConnection db,NpgsqlTransaction tx,long character,int formationClass)
    {
        using var c=new NpgsqlCommand("SELECT times,big_times,wish FROM local_war_book_guarantee WHERE character_id=$1 AND formation_class=$2 FOR UPDATE",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(formationClass);
        using var r=c.ExecuteReader();
        return r.Read()?(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2)):(LittleGuarantee,0,0);
    }
    private static void SaveGuarantee(NpgsqlConnection db,NpgsqlTransaction tx,long character,int formationClass,int times,int big,int wish,long now)
    {
        using var c=new NpgsqlCommand("""
            INSERT INTO local_war_book_guarantee(character_id,formation_class,times,big_times,wish,revision,updated_ms) VALUES($1,$2,$3,$4,$5,$6,$7)
            ON CONFLICT(character_id,formation_class) DO UPDATE SET times=excluded.times,big_times=excluded.big_times,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,db,tx);
        foreach(var v in new object[]{character,formationClass,times,big,wish,Revision,now})c.Parameters.AddWithValue(v);
        c.ExecuteNonQuery();
    }

    // ---------------------------------------------------------------- type converter
    public IReadOnlyDictionary<int,(int Type,int Formation)> TypeItems=>books.Rules.TypeExchange;
    // New configuration: slot digit (third digit of 7 Q T FF VV A) replaced; otherwise the variant-00 book with the same
    // quality, formation and inscription count in the target slot.
    public int TypeTarget(int cfg,int type)
    {
        var text=cfg.ToString(CultureInfo.InvariantCulture);
        if(text.Length==8 && int.TryParse(text[..2]+type.ToString(CultureInfo.InvariantCulture)+text[3..],NumberStyles.None,CultureInfo.InvariantCulture,out var swapped) &&
           books.Rules.Books.TryGetValue(swapped,out var s) && s.Type==type)return swapped;
        var b=books.Rules.Books[cfg];
        return books.Rules.Books.Values.Where(x=>x.Type==type && x.Quality==b.Quality && x.Formation==b.Formation && x.Affixes==b.Affixes)
            .OrderBy(x=>x.Id).Select(x=>x.Id).FirstOrDefault() is var id && id>0?id:throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookCfgNotFound,"type-target");
    }
    public LocalCommanderResult Execute(LocalFormationWire wire,VersionedProtocolAdapter.GatewayFrame request,long account,long character,string key,int heroKvkState)
    {
        var f=request.Fields!;
        var id=f.GetValueOrDefault("WarBookId") as string is { Length:>0 } s?s:throw new KeyNotFoundException("WarBookId");
        var item=f.TryGetValue("ItemId",out var i) && i is not null?Convert.ToInt32(i,CultureInfo.InvariantCulture):0;
        var type=f.TryGetValue("Type",out var t) && t is not null?Convert.ToInt32(t,CultureInfo.InvariantCulture):0;
        return ConvertType(account,character,key,id,item,type);
    }
    public LocalCommanderResult ConvertType(long account,long character,string key,string id,int item,int type)=>books.Commanders.ExecuteExternal(account,character,key,
        "war-book-trans-type",new JsonObject{["WarBookId"]=id,["ItemId"]=item,["Type"]=type,["Revision"]=Revision},op=>
    {
        var row=LocalWarBookStore.Get(op.Db,op.Tx,character,id)??throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookNotFound,"war-book-not-owned");
        var cfg=books.Rules.Config(id);
        if(!TypeItems.TryGetValue(item,out var converter))throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"not-a-type-converter");
        if(cfg.Quality!=5 || cfg.Formation!=converter.Formation || converter.Type!=5 && converter.Type!=cfg.Type)
            throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookNotSuit,"type-converter-does-not-fit");
        if(type is <1 or >LocalWarBookRules.Slots || type==cfg.Type)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"type-target-slot");
        var target=TypeTarget(cfg.Id,type);
        var holder=LocalWarBookStore.HeroOf(row.Book);
        if(holder!=0 && op.PeekHero(holder) is not null)
        {
            var hero=op.Hero(holder);
            if(hero["State"] is { } st && st.GetValue<int>() is not (0 or 1))throw new LocalCommanderDeniedException(LocalWarBookRules.OffHeroNotHome,"hero-not-home");
            LocalWarBookStore.Unwear(hero,id);
        }
        if(op.Item(item)<1)throw new LocalCommanderDeniedException(LocalCommanderRules.ItemNotEnough,"type-converter-item");
        op.ChangeItem(item,-1);
        long seq;
        using(var c=new NpgsqlCommand("SELECT seq FROM local_war_books WHERE character_id=$1 AND id=$2",op.Db,op.Tx))
        {c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(id);seq=Convert.ToInt64(c.ExecuteScalar(),CultureInfo.InvariantCulture);}
        var fresh=books.Rules.Create(target,seq,books.Random);
        // Inscriptions: formation-bound ones follow the new slot (same formation and kind); the rest of the drawn ones fill up.
        var bound=(row.Book["Affixs"] as JsonArray??[]).Select(a=>a!.GetValue<int>())
            .Where(a=>books.Rules.Affixes.TryGetValue(a,out var x) && x.Formation>0)
            .Select(a=>books.Rules.Affixes[a] is var x && books.Rules.AffixByFormation.TryGetValue((x.Formation,type,x.Type),out var n)?n:0).Where(a=>a>0).ToList();
        var drawn=(fresh["Affixs"] as JsonArray??[]).Select(a=>a!.GetValue<int>()).Where(a=>!bound.Contains(a)).ToList();
        var affixes=bound.Concat(drawn).Take(books.Rules.Books[target].Affixes).ToArray();
        var book=fresh;
        book["Affixs"]=new JsonArray(affixes.Select(a=>(JsonNode)a).ToArray());
        book["Lock"]=row.Book["Lock"]?.GetValue<bool>()==true;book["IsSelected"]=true;
        book["RerandomTimes"]=row.Book["RerandomTimes"]?.GetValue<int>()??0;
        using(var c=new NpgsqlCommand("UPDATE local_war_books SET id=$3,cfg_id=$4,book=$5::jsonb,rerand=NULL,hero_id=0,updated_ms=$6 WHERE character_id=$1 AND id=$2",op.Db,op.Tx))
        {
            foreach(var v in new object[]{character,id,(string)book["Id"]!,target,book.ToJsonString(),op.Now})c.Parameters.AddWithValue(v);
            if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned war book row changed");
        }
        return new JsonObject{["Books"]=new JsonArray(book.DeepClone()),["Deleted"]=new JsonArray(id),
            ["Reply"]=new JsonObject{["Api"]="ApiWarBookTransTypeAck",["WarBook"]=book.DeepClone()}};
    });
}
