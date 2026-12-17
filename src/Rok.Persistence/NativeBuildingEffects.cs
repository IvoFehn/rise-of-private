using System.Data;
using System.Globalization;
using Npgsql;

namespace Rok.Persistence;

// Building component only. Troops, technologies, commanders, peak statistics,
// capacity bonuses and native delivery require separate rules and acceptance.
public sealed class NativeBuildingEffectCatalog
{
    private readonly Dictionary<(long Schema,int Type,int Level),(long RowId,long Power)> _rows;
    private readonly HashSet<(long Schema,int Type)> _types;
    public NativeBuildingEffectCatalog(NativeBuildingRuleSet rules)
    {
        rules.Validate();
        _rows=rules.Rows.ToDictionary(r=>(r.Numbers["Schema"],checked((int)r.Numbers["Type"]),checked((int)r.Numbers["Level"])),
            r=>(r.Numbers["ID"],r.Numbers["Power"]));
        _types=_rows.Keys.Select(k=>(k.Schema,k.Type)).ToHashSet();
        if(_rows.Values.Any(r=>r.Power<0))throw new InvalidDataException("Negative original building power");
    }
    public NativeBuildingPowerProjection Project(IEnumerable<NativeBuildingEffectInput> buildings)
    {
        var identities=new HashSet<string>(StringComparer.Ordinal);
        var result=new List<NativeBuildingPowerEntry>();long total=0;
        foreach(var b in buildings.OrderBy(b=>b.Id,StringComparer.Ordinal))
        {
            if(string.IsNullOrWhiteSpace(b.Id) || !identities.Add(b.Id) || b.Schema<0 || b.Type<1 || b.Level<0 || b.State is <1 or >4)
                throw new InvalidDataException("Ambiguous original building identity/state");
            if(!_types.Contains((b.Schema,b.Type)) || b.Level>0 && !_rows.ContainsKey((b.Schema,b.Type,b.Level)))
                throw new InvalidDataException("Unknown original building variant/level");
            // Building=3 and NoExist=4 never contribute before a stored completion.
            if(b.State is 3 or 4)
            {
                result.Add(new(b.Id,b.Type,b.Schema,b.Level,b.State,null,0));continue;
            }
            if(b.Level<1 || !_rows.TryGetValue((b.Schema,b.Type,b.Level),out var row))
                throw new InvalidDataException("No exact original schema/type/completed-level power row");
            total=checked(total+row.Power);
            result.Add(new(b.Id,b.Type,b.Schema,b.Level,b.State,row.RowId,row.Power));
        }
        return new(total,result.ToArray(),NativeBuildingRuleSet.OriginalTableSha256,NativeBuildingRuleSet.OriginalRowsHash);
    }
}
public sealed record NativeBuildingEffectInput(string Id,int Type,long Schema,int Level,int State);
public sealed record NativeBuildingPowerEntry(string Id,int Type,long Schema,int CompletedLevel,int State,long? SourceRowId,long Power);
public sealed record NativeBuildingPowerProjection(long BuildingPower,NativeBuildingPowerEntry[] Buildings,string OriginalTableSha256,string OriginalRowsSha256);

// Repeatable read binds the ownership decision and building rows to one snapshot.
// Reading effects does not advance jobs, charge costs or append any event.
public sealed class NativeBuildingEffectsStore:IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeBuildingEffectCatalog _catalog;
    public NativeBuildingEffectsStore(string connectionString,NativeBuildingRuleSet rules)
    {
        var config=new NpgsqlConnectionStringBuilder(connectionString);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))
            throw new ArgumentException("Building effects require authenticated loopback storage");
        _catalog=new(rules);_data=NpgsqlDataSource.Create(config.ToString());
    }
    public NativeBuildingPowerProjection Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        using(var access=new NpgsqlCommand("SET TRANSACTION READ ONLY",db,tx))access.ExecuteNonQuery();
        using(var owner=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",db,tx))
        {
            owner.Parameters.AddWithValue(character);owner.Parameters.AddWithValue(account);
            if(owner.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Foreign building effects requested");
        }
        var buildings=new List<NativeBuildingEffectInput>();
        using(var cmd=new NpgsqlCommand("""
            SELECT id,kind,native_schema,level,
              CASE WHEN kind='2' AND state IS NULL AND build_end_ms IS NOT NULL THEN 3 ELSE coalesce(state,1) END
            FROM buildings WHERE character_id=$1 ORDER BY id
            """,db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                var kind=r.GetString(1);
                var type=kind=="city_hall"?1:int.TryParse(kind,NumberStyles.None,CultureInfo.InvariantCulture,out var parsed)?parsed:
                    throw new InvalidDataException("Unknown stored building type");
                buildings.Add(new(r.GetString(0),type,r.GetInt64(2),r.GetInt32(3),r.GetInt32(4)));
            }
        }
        var result=_catalog.Project(buildings);tx.Commit();return result;
    }
    public void Dispose()=>_data.Dispose();
}
