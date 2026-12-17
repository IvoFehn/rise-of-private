using System.Text.Json;

// Original system mail templates (systemmail_systemmail) and their rewards
// (rewards_Rewards). Values come from the original catalogue; only the decision
// when a template is sent is an own rule (docs/local-rules/mail.md).
public sealed record LocalMailTemplate(int Id,string Box,int Type,int Param,long RewardId,string ZoneX);

public sealed class LocalMailCatalogue
{
    private readonly Dictionary<int,LocalMailTemplate> _templates;
    private readonly LocalMailTemplate[] _rows;
    private readonly Dictionary<long,LocalMailLoot[]> _rewards;
    private readonly HashSet<int> _items;
    public LocalMailCatalogue(IEnumerable<LocalMailTemplate> templates,IReadOnlyDictionary<long,LocalMailLoot[]> rewards,IEnumerable<int> items)
    {
        // Twelve original IDs occur in several rows (the client keys by Type/Param);
        // such IDs are ambiguous and cannot be sent by ID.
        _rows=templates.ToArray();
        _templates=_rows.GroupBy(t=>t.Id).Where(g=>g.Count()==1).ToDictionary(g=>g.Key,g=>g.Single());
        _rewards=rewards.ToDictionary(p=>p.Key,p=>p.Value);
        _items=items.ToHashSet();
    }
    public static LocalMailCatalogue Load(string cataloguePath)
    {
        using var stream=File.OpenRead(cataloguePath);
        using var doc=JsonDocument.Parse(stream,new JsonDocumentOptions{MaxDepth=64});
        Dictionary<string,JsonElement>[] Table(string name)
        {
            var table=doc.RootElement.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()==name);
            var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
            return table.GetProperty("rows").EnumerateArray()
                .Select(r=>columns.Select((c,i)=>(c,v:r[i].Clone())).ToDictionary(x=>x.c,x=>x.v)).ToArray();
        }
        var templates=Table("systemmail_systemmail").Select(r=>new LocalMailTemplate(r["ID"].GetInt32(),r["Box"].GetString()!,
            r["Type"].GetInt32(),r["Param"].GetInt32(),r["Reward"].GetInt64(),r["ZoneX"].GetString()!)).ToArray();
        var rewards=Table("rewards_Rewards").GroupBy(r=>r["ID"].GetInt64()).ToDictionary(g=>g.Key,g=>g
            .OrderBy(r=>r["DefaultSortIndex"].GetInt64())
            .Select(r=>new LocalMailLoot(r["Type"].GetInt32(),r["SubType"].GetInt32(),r["Value"].GetInt64())).ToArray());
        var items=Table("items_items").Select(r=>r["ID"].GetInt32()).ToArray();
        return new(templates,rewards,items);
    }
    public LocalMailTemplate Template(int id)=>_templates.TryGetValue(id,out var t)?t:throw new InvalidDataException("Unknown or ambiguous original system mail template");
    public IEnumerable<LocalMailTemplate> Templates=>_templates.Values;
    // The client keys templates by Type/Param (MailSys); this also reaches rows whose ID is ambiguous.
    public LocalMailTemplate TemplateByTypeParam(int type,int param)=>_rows.Where(t=>t.Type==type && t.Param==param).ToArray() is [var only]?only
        :throw new InvalidDataException("Unknown or ambiguous original system mail Type/Param");
    public int RowCount=>_rows.Length;
    public LocalMailLoot[] Reward(long id)=>id==0?[]:_rewards.TryGetValue(id,out var r)?r:throw new InvalidDataException("Unknown original reward group");
    public bool IsItem(int id)=>_items.Contains(id);
}
