using System.Text.Json.Nodes;
using Npgsql;

// Own rule local-warbook-pages-v1 (formation.warBookPages, docs/local-rules/formation.md section 19): player-wide war-book
// archive pages (client HeroFormationHandler protos 123-131: BuildAllArchive / SaveWarBookArchive / UseArchive / DelArchive /
// ChangeArchiveName). A page is {PageIndex, PageName, FormationArchive{Formation, Archive[{Slot, WarBookId}]}}.
//  - 6101 ApiGetWarBookPagesReq {Pages} -> ApiGetWarBookPagesAck{Pages} (all stored pages, or the requested indexes).
//  - 6103 ApiSaveWarBookPageReq (WarBookPage) -> CommAck; the client stores the page itself on OK.
//  - 6104 ApiChooseHeroPageReq {HeroId, PageIndex} -> the page is worn by the commander exactly like ApiOnWarBooksReq
//    (local-warbooks-v1 rules, HeroUpdateNtf + WarBooksUpdateNtf) -> CommAck; the client then fires EVENT_WAR_BOOK_LIST_NTF.
//  - 6105 ApiDelWarBookPagesReq {Pages} -> CommAck, 6106 ApiWarBookPageNameSaveReq {PageIdx, Name} -> CommAck.
// Own limits: page index 1..PageLimit (20), name <= 64 characters, formation 0 or a selectable formation, slots 1..4 once.
// Books that are no longer owned are dropped when a page is chosen (the client shows them as missing).
public sealed class LocalWarBookPages(string connection,LocalWarBookStore books)
{
    public const string Revision="local-warbook-pages-v1";
    public const int PageLimit=20,NameLimit=64;
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_war_book_pages(
          character_id bigint NOT NULL REFERENCES characters(id),page_index integer NOT NULL CHECK(page_index>0),
          name text NOT NULL,archive jsonb NOT NULL,revision text NOT NULL,updated_ms bigint NOT NULL,PRIMARY KEY(character_id,page_index));
        """;
    public static LocalWarBookPages? Current {get;set;}
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519049)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    private static NpgsqlCommand Cmd(NpgsqlConnection db,NpgsqlTransaction? tx,string sql,params object[] args)
    {var c=new NpgsqlCommand(sql,db,tx);foreach(var a in args)c.Parameters.AddWithValue(a);return c;}
    private NpgsqlConnection Open(long account,long character)
    {
        var db=new NpgsqlConnection(connection);db.Open();
        using var c=Cmd(db,null,"SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",character,account);
        if(c.ExecuteScalar() is not true){db.Dispose();throw new UnauthorizedAccessException("Character does not belong to the account");}
        return db;
    }
    public sealed record Page(int Index,string Name,int Formation,(int Slot,string WarBookId)[] Slots);

    public List<Page> List(long account,long character,IReadOnlyCollection<int> filter)
    {
        using var db=Open(account,character);
        var list=new List<Page>();
        using var c=Cmd(db,null,"SELECT page_index,name,archive::text FROM local_war_book_pages WHERE character_id=$1 ORDER BY page_index",character);
        using var r=c.ExecuteReader();
        while(r.Read())
        {
            if(filter.Count>0 && !filter.Contains(r.GetInt32(0)))continue;
            var a=JsonNode.Parse(r.GetString(2))!.AsObject();
            list.Add(new(r.GetInt32(0),r.GetString(1),a["Formation"]!.GetValue<int>(),
                a["Archive"]!.AsArray().Select(s=>(s!["Slot"]!.GetValue<int>(),(string)s["WarBookId"]!)).ToArray()));
        }
        return list;
    }
    public static Dictionary<string,object?> Wire(Page p)=>new()
    {
        ["PageIndex"]=p.Index,["PageName"]=p.Name,
        ["FormationArchive"]=new Dictionary<string,object?>{["Formation"]=p.Formation,
            ["Archive"]=p.Slots.Select(s=>(object)new Dictionary<string,object?>{["Slot"]=s.Slot,["WarBookId"]=s.WarBookId}).ToArray()}
    };
    private static void RequireIndex(int index){if(index is <1 or >PageLimit)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-index");}

    // ApiSaveWarBookPageReq: formation 0 (empty page) or a selectable formation; slots 1..4 once; every non-empty book owned,
    // fitting its slot and the formation class (same checks as wearing, without changing any commander).
    public void Save(long account,long character,int index,string name,int formation,IReadOnlyList<(int Slot,string WarBookId)> slots,long now)
    {
        RequireIndex(index);
        if(name.Length>NameLimit)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-name");
        if(slots.Any(s=>s.Slot is <1 or >LocalWarBookRules.Slots) || slots.Select(s=>s.Slot).Distinct().Count()!=slots.Count)
            throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-slots");
        if(formation!=0 && !books.Formation.Rows.ContainsKey(formation))throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotFound,"page-formation");
        using var db=Open(account,character);using var tx=db.BeginTransaction();
        var kept=new List<(int,string)>();
        foreach(var (slot,id) in slots)
        {
            if(string.IsNullOrEmpty(id))continue;
            if(LocalWarBookStore.Get(db,tx,character,id) is null)throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookNotFound,"page-book-not-owned");
            var cfg=books.Rules.Config(id);
            if(cfg.Type!=slot)throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookCanNotSlot,"page-book-slot");
            if(formation!=0 && !books.Formation.SameClass(cfg.Formation,formation))throw new LocalCommanderDeniedException(LocalWarBookRules.WarBookNotSuit,"page-book-formation");
            kept.Add((slot,id));
        }
        var archive=new JsonObject{["Formation"]=formation,["Archive"]=new JsonArray(kept.OrderBy(k=>k.Item1).Select(k=>(JsonNode)new JsonObject{["Slot"]=k.Item1,["WarBookId"]=k.Item2}).ToArray())};
        using(var c=Cmd(db,tx,"""
            INSERT INTO local_war_book_pages(character_id,page_index,name,archive,revision,updated_ms) VALUES($1,$2,$3,$4::jsonb,$5,$6)
            ON CONFLICT(character_id,page_index) DO UPDATE SET name=excluded.name,archive=excluded.archive,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,character,index,name,archive.ToJsonString(),Revision,now))c.ExecuteNonQuery();
        tx.Commit();
    }
    public void Rename(long account,long character,int index,string name,long now)
    {
        RequireIndex(index);
        if(name.Length>NameLimit)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-name");
        using var db=Open(account,character);
        using var c=Cmd(db,null,"UPDATE local_war_book_pages SET name=$3,updated_ms=$4 WHERE character_id=$1 AND page_index=$2",character,index,name,now);
        if(c.ExecuteNonQuery()!=1)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-unknown");
    }
    public void Delete(long account,long character,IReadOnlyList<int> pages)
    {
        if(pages.Count==0)throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-none");
        foreach(var p in pages)RequireIndex(p);
        using var db=Open(account,character);
        using var c=Cmd(db,null,"DELETE FROM local_war_book_pages WHERE character_id=$1 AND page_index = ANY($2)",character,pages.ToArray());c.ExecuteNonQuery();
    }
    // ApiChooseHeroPageReq: the stored page worn by the commander (activate path of ApiOnWarBooksReq); missing books dropped.
    public LocalCommanderResult Choose(long account,long character,string key,int heroKvkState,int hero,int index)
    {
        RequireIndex(index);
        var page=List(account,character,[index]).SingleOrDefault()??throw new LocalCommanderDeniedException(LocalFormationRules.BadParam,"page-unknown");
        if(page.Formation==0)throw new LocalCommanderDeniedException(LocalFormationRules.FormationNotFound,"page-empty");
        var owned=books.List(account,character).Books.Select(b=>(string)b["Id"]!).ToHashSet(StringComparer.Ordinal);
        return books.SetFormation(account,character,key,heroKvkState,hero,page.Formation,page.Slots.Where(s=>owned.Contains(s.WarBookId)).ToArray(),true);
    }
}
