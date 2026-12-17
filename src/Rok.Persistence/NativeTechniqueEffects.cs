using System.Data;
using Npgsql;

namespace Rok.Persistence;

// Technique component only. The declared Power of each completed technique level
// is summed over the character's durable technique state, so a stored completion
// contributes exactly once. The total is a projection of committed state; it is
// not an assertion about the original server's governor power formula, which
// remains unrecovered together with troops, commander and peak statistics.
public sealed class NativeTechniqueEffectCatalog
{
    private readonly Dictionary<(long Schema,int Type,int Level),(long RowId,long Power)> _rows;
    public NativeTechniqueEffectCatalog(NativeTechniqueRuleSet rules)
    {
        rules.Validate();
        _rows=rules.Rows.ToDictionary(r=>(rules.Schema,checked((int)r.Numbers["Type"]),checked((int)r.Numbers["Level"])),
            r=>(r.Numbers["ID"],r.Numbers["Power"]));
        if(_rows.Values.Any(r=>r.Power<0))throw new InvalidDataException("Negative original technique power");
    }
    public NativeTechniquePowerProjection Project(IEnumerable<NativeTechniqueEffectInput> techniques,long schema)
    {
        var identities=new HashSet<int>();
        var result=new List<NativeTechniquePowerEntry>();long total=0;
        foreach(var t in techniques.OrderBy(t=>t.Type))
        {
            if(t.Type<1 || !identities.Add(t.Type) || schema!=0)
                throw new InvalidDataException("Ambiguous original technique identity");
            // Level 0 is "never researched" and contributes nothing; a researched
            // technique must resolve to its exact declared row or be rejected.
            if(t.Level==0){result.Add(new(t.Type,0,0,null,0));continue;}
            if(t.Level<1 || !_rows.TryGetValue((schema,t.Type,t.Level),out var row))
                throw new InvalidDataException("No exact original technique type/level power row");
            total=checked(total+row.Power);
            result.Add(new(t.Type,t.Level,t.State,row.RowId,row.Power));
        }
        return new(total,result.ToArray(),NativeTechniqueRuleSet.OriginalRowsSha256);
    }
}
public sealed record NativeTechniqueEffectInput(int Type,int Level,int State);
public sealed record NativeTechniquePowerEntry(int Type,int CompletedLevel,int State,long? SourceRowId,long Power);
public sealed record NativeTechniquePowerProjection(long TechniquePower,NativeTechniquePowerEntry[] Techniques,string DeclaredRowsSha256);

public sealed class NativeTechniqueEffectsStore:IDisposable
{
    private readonly NpgsqlDataSource _data;
    private readonly NativeTechniqueEffectCatalog _catalog;
    private readonly long _schema;
    public NativeTechniqueEffectsStore(string connectionString,NativeTechniqueRuleSet rules)
    {
        var config=new NpgsqlConnectionStringBuilder(connectionString);
        if(config.Host!="127.0.0.1" || string.IsNullOrWhiteSpace(config.Password))
            throw new ArgumentException("Technique effects require authenticated loopback storage");
        _catalog=new(rules);_schema=rules.Schema;_data=NpgsqlDataSource.Create(config.ToString());
    }
    public NativeTechniquePowerProjection Read(long account,long character)
    {
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction(IsolationLevel.RepeatableRead);
        using(var access=new NpgsqlCommand("SET TRANSACTION READ ONLY",db,tx))access.ExecuteNonQuery();
        using(var owner=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",db,tx))
        {
            owner.Parameters.AddWithValue(character);owner.Parameters.AddWithValue(account);
            if(owner.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Foreign technique effects requested");
        }
        var techniques=new List<NativeTechniqueEffectInput>();
        using(var cmd=new NpgsqlCommand("SELECT type,level,state,native_schema FROM technique_states WHERE character_id=$1 ORDER BY type",db,tx))
        {
            cmd.Parameters.AddWithValue(character);using var r=cmd.ExecuteReader();
            while(r.Read())
            {
                if(r.GetInt64(3)!=_schema)throw new InvalidDataException("Unknown stored technique schema");
                techniques.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2)));
            }
        }
        var result=_catalog.Project(techniques,_schema);tx.Commit();return result;
    }
    public void Dispose()=>_data.Dispose();
}
