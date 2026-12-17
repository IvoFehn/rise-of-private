using Microsoft.Data.Sqlite;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Rok.Persistence;

public sealed record LegacySnapshot(string Sha256, IReadOnlyDictionary<string,IReadOnlyList<IReadOnlyDictionary<string,object?>>> Tables)
{
    public static readonly IReadOnlyDictionary<string,string[]> Columns = new SortedDictionary<string,string[]>
    {
        ["accounts"]=["id","nickname","food","stone","gathered"],
        ["buildings"]=["account_id","kind","level"],
        ["actions"]=["id","account_id","kind","detail","created_utc"],
        ["native_resources"]=["account_id","wood"],
        ["native_values"]=["account_id","key","value"],
        ["native_armies"]=["account_id","hero_id","hero_level","skill_id","unit_id","unit_count"],
        ["native_farms"]=["account_id","pos_x","pos_y","build_end_ms","production_numerator","updated_ms"],
        ["native_starter_buildings"]=["account_id","id","type","level","pos_x","pos_y","state"],
        ["native_world_marches"]=["account_id","march_id","unit_count","start_x","start_y","dst_x","dst_y","started_ms","arrived_ms","collected_ms","returned_ms","completed"]
    };
    public static LegacySnapshot Read(string path)
    {
        using var db=new SqliteConnection(new SqliteConnectionStringBuilder {DataSource=Path.GetFullPath(path),Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString());
        db.Open();using var tx=db.BeginTransaction(deferred:true);
        using var cmd=db.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="PRAGMA integrity_check";
        if(cmd.ExecuteScalar() as string!="ok")throw new InvalidDataException("Legacy SQLite integrity check failed");
        cmd.CommandText="SELECT name FROM sqlite_master WHERE type='table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        var names=new List<string>();using(var r=cmd.ExecuteReader()){while(r.Read())names.Add(r.GetString(0));}
        if(!names.SequenceEqual(Columns.Keys))throw new InvalidDataException("Unknown or missing legacy tables; explicit migration required");
        var tables=new SortedDictionary<string,IReadOnlyList<IReadOnlyDictionary<string,object?>>>();
        foreach(var (table,columns) in Columns)
        {
            cmd.CommandText=$"PRAGMA table_info({table})";
            var actual=new List<string>();using(var r=cmd.ExecuteReader()){while(r.Read())actual.Add(r.GetString(1));}
            if(!actual.SequenceEqual(columns))throw new InvalidDataException("Unknown legacy columns: "+table);
            cmd.CommandText=$"SELECT * FROM {table} ORDER BY rowid";
            var rows=new List<IReadOnlyDictionary<string,object?>>();
            using(var r=cmd.ExecuteReader())
            {
                while(r.Read())
                {
                    var row=new SortedDictionary<string,object?>();
                    for(int i=0;i<r.FieldCount;i++)
                    {
                        var value=r.IsDBNull(i)?null:r.GetValue(i);
                        if(value is not (null or string or long or double))throw new InvalidDataException("Unsupported legacy value type");
                        row.Add(r.GetName(i),value);
                    }
                    rows.Add(row);
                }
            }
            tables.Add(table,rows);
        }
        tx.Commit();
        return new(Checksum(tables),tables);
    }
    public static string Checksum(IReadOnlyDictionary<string,IReadOnlyList<IReadOnlyDictionary<string,object?>>> tables)
        =>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(tables)))).ToLowerInvariant();
}
