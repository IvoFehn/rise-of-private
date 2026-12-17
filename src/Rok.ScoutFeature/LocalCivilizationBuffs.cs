using System.Text.Json;
using Npgsql;
using Rok.Persistence;

// Own rule local-civilization-buffs-v1 (docs/local-rules/fte.md, "Zivilisationsboni"). The civilization a character chose
// (characters.civilization 1..15) contributes the BuffType1..4/BuffValue1..4 of its original civilization_CivBuff row
// (CivilizationChoose_Info.DefaultCivBuff = civilization_CivBuff.CivID) as the LocalBuffs source "civilization" to every
// server consumer of the city-wide buffs (gathering, building/research/training/healing speed, troop attack/defence/health in
// the local battle, march speed, load, ...). Values are fractions as in the table (0.05 = +5 %); buff types without a
// buffcount_BuffCount row are skipped like the skin source. Section "civilizationBuffs" {enabled, revision} of
// ROK_LOCAL_GAME_RULES; absent or disabled: no civilization bonus (previous behaviour).
public sealed record LocalCivilizationBuffSettings(bool Enabled,string Revision)
{
    public static LocalCivilizationBuffSettings? Current {get;}=Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));
    public static LocalCivilizationBuffSettings? Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return null;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        return Parse(doc.RootElement);
    }
    public static LocalCivilizationBuffSettings? Parse(JsonElement root)
    {
        if(!root.TryGetProperty("civilizationBuffs",out var e))return null;
        if(e.ValueKind!=JsonValueKind.Object || e.EnumerateObject().Any(p=>p.Name is not ("enabled" or "revision" or "documentation")))
            throw new InvalidDataException("Exact civilizationBuffs settings required");
        var revision=e.GetProperty("revision").GetString()??"";
        if(revision!=LocalCivilizationBuffs.Revision)throw new InvalidDataException("civilizationBuffs revision must be "+LocalCivilizationBuffs.Revision);
        var enabled=e.GetProperty("enabled").GetBoolean();
        return enabled?new(true,revision):null;
    }
}

public sealed class LocalCivilizationBuffs
{
    public const string Revision="local-civilization-buffs-v1";
    public const string Source="civilization";
    public static LocalCivilizationBuffs? Current {get;set;}
    public sealed record CivBuff(int Row,int Civilization,(int Type,double Value,int Op)[] Buffs);
    public IReadOnlyDictionary<int,CivBuff> ByCivilization {get;}

    public LocalCivilizationBuffs(Func<string,Dictionary<string,JsonElement>[]> table)
    {
        static int I(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?(int)v.GetDouble():0;
        static double D(Dictionary<string,JsonElement> r,string k)=>r.TryGetValue(k,out var v) && v.ValueKind==JsonValueKind.Number?v.GetDouble():0;
        var ops=table("buffcount_BuffCount").Where(r=>I(r,"BuffId")>0).GroupBy(r=>I(r,"BuffId")).ToDictionary(g=>g.Key,g=>I(g.First(),"Op"));
        var rows=table("civilization_CivBuff").ToDictionary(r=>I(r,"CivID"));
        var result=new Dictionary<int,CivBuff>();
        foreach(var choose in table("CivilizationChoose_Info"))
        {
            var civ=I(choose,"Id");
            if(!rows.TryGetValue(I(choose,"DefaultCivBuff"),out var row))throw new InvalidDataException("Original civilization buff row missing for civilization "+civ);
            var buffs=Enumerable.Range(1,4).Select(i=>(Type:I(row,"BuffType"+i),Value:D(row,"BuffValue"+i)))
                .Where(b=>b.Type>0 && b.Value!=0 && ops.ContainsKey(b.Type)).Select(b=>(b.Type,b.Value,ops[b.Type])).ToArray();
            result.Add(civ,new(I(row,"ID"),civ,buffs));
        }
        if(result.Count!=15 || !Enumerable.Range(1,15).All(result.ContainsKey))throw new InvalidDataException("Original civilizations 1..15 required");
        ByCivilization=result;
    }

    public static int Civilization(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
    {
        using var c=new NpgsqlCommand("SELECT civilization FROM characters WHERE id=$1",db,tx);c.Parameters.AddWithValue(character);
        return c.ExecuteScalar() is int civ?civ:0;
    }
    // Login push: the client (BuffHandler.GetBuffValueById) only knows the bonuses the server announces; buffcount_BuffSource 5
    // "civilization" -> ApiBuffNtf{Key "civilization", Buff{Nodes[{Key "civilization.<CivBuff ID>", Op, Type, Vf, Expire 0}]}}.
    public string? Connection {get;init;}
    public Dictionary<string,object?> BuffNodes(long character)
    {
        using var db=new NpgsqlConnection(Connection??throw new InvalidOperationException("Civilization buffs need a connection"));db.Open();
        return BuffNodes(Civilization(db,null,character));
    }
    public Dictionary<string,object?> BuffNodes(int civilization)=>new()
    {
        ["Nodes"]=ByCivilization.TryGetValue(civilization,out var row)
            ?row.Buffs.Select(b=>(object)new Dictionary<string,object?>{["Key"]=Source+"."+row.Row.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Op"]=b.Op,["Type"]=b.Type,["Vf"]=b.Value,["Expire"]=0L}).ToArray():Array.Empty<object>()
    };
    public byte[] LoginFrame(VersionedProtocolAdapter protocol,long character)=>protocol.Frame("ApiBuffNtf",new Dictionary<string,object?>{["Key"]=Source,["Buff"]=BuffNodes(character)});
    // LocalBuffs source "civilization" (registered with LocalBuffs.ConfigureCivilization).
    public IEnumerable<LocalBuffEntry> BuffEntries(NpgsqlConnection db,NpgsqlTransaction? tx,long character)
        =>ByCivilization.TryGetValue(Civilization(db,tx,character),out var row)
            ?row.Buffs.Select(b=>new LocalBuffEntry(b.Type,b.Value,b.Op,0,0,row.Row){Source=Source}).ToArray():[];
}
