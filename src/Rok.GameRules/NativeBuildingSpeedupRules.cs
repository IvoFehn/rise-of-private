using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text.Json;

namespace Rok.GameRules;

// Sourced item effects only. This does not infer server overflow/completion,
// expiry, free-completion, retry identity or error-code policy from the UI.
public sealed class NativeBuildingSpeedupRules
{
    public const string CatalogSha256=NativeHeroExperienceRules.OriginalCatalogSha256;
    private readonly Dictionary<int,NativeBuildingSpeedupItem> _items=[];
    public ReadOnlyCollection<NativeBuildingSpeedupItem> Items {get;}
    public NativeBuildingSpeedupRules(string path)
    {
        var bytes=File.ReadAllBytes(path);
        if(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()!=CatalogSha256)
            throw new InvalidDataException("Exact original speedup catalog required");
        using var json=JsonDocument.Parse(bytes);
        var root=json.RootElement;
        if(root.GetProperty("clientBuild").GetString()!="1.1.12.20" || root.GetProperty("sourceSha256").GetString()!=NativeHeroExperienceRules.OriginalExcelSha256)
            throw new InvalidDataException("Original speedup source build differs");
        var table=root.GetProperty("tables").EnumerateArray().Single(t=>t.GetProperty("name").GetString()=="items_items");
        var columns=table.GetProperty("columns").EnumerateArray().Select(c=>c.GetProperty("name").GetString()!).ToArray();
        if(columns.Distinct(StringComparer.Ordinal).Count()!=columns.Length || table.GetProperty("rows").GetArrayLength()!=8857)
            throw new InvalidDataException("Original item table shape differs");
        foreach(var values in table.GetProperty("rows").EnumerateArray())
        {
            if(values.GetArrayLength()!=columns.Length)throw new InvalidDataException("Original item row width differs");
            var row=columns.Select((c,i)=>(c,v:values[i])).ToDictionary(p=>p.c,p=>p.v);
            var id=row["ID"].GetInt32();
            if(!(id is >=34 and <=43 or >=57 and <=70))continue;
            var target=row["Target"].GetInt32();var seconds=row["OpValue"].GetInt64();
            if(row["OpType"].GetInt32()!=3 || row["SubType"].GetInt32()!=3 || target!=(id>=61?2:1) || seconds<=0)
                throw new InvalidDataException("Original building/all speedup item changed");
            _items.Add(id,new(id,target,seconds));
        }
        if(_items.Count!=24)throw new InvalidDataException("Complete sourced basic speedup family required");
        Items=Array.AsReadOnly(_items.Values.OrderBy(i=>i.Id).ToArray());
    }
    public NativeBuildingSpeedupItem Get(int id)=>_items.TryGetValue(id,out var item)?item:throw new InvalidDataException("Item has no admitted original building speedup effect");
    public long ReductionMilliseconds(IEnumerable<(int Id,long Count)> use)
    {
        long total=0;var ids=new HashSet<int>();
        foreach(var (id,count) in use)
        {
            if(count<=0 || !ids.Add(id))throw new InvalidDataException("Positive unique speedup item counts required");
            total=checked(total+checked(checked(Get(id).Seconds*count)*1000));
        }
        if(total<=0)throw new InvalidDataException("Nonempty speedup consumption required");
        return total;
    }
}
public sealed record NativeBuildingSpeedupItem(int Id,int Target,long Seconds);
