using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Rok.Persistence;

// Ledger for own additive schemas introduced after the retained recovery export.
// schema_revisions is compared row-for-row with that export, so later own
// migrations are recorded here instead. Each named schema is applied once and
// must keep its exact checksum; a changed text requires a new name.
public static class LocalSchemaLedger
{
    public static void Apply(NpgsqlConnection db,NpgsqlTransaction tx,string name,string sql)
    {
        if(string.IsNullOrWhiteSpace(name) || name.Length>100)throw new ArgumentException("Explicit schema name required");
        Execute(db,tx,"SELECT pg_advisory_xact_lock(726510021)");
        Execute(db,tx,"""
            CREATE TABLE IF NOT EXISTS local_schema_ledger(
             name text PRIMARY KEY CHECK(length(name) BETWEEN 1 AND 100),
             checksum text NOT NULL CHECK(checksum ~ '^[a-f0-9]{64}$'),
             applied_at timestamptz NOT NULL DEFAULT now())
            """);
        var checksum=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sql))).ToLowerInvariant();
        using var read=new NpgsqlCommand("SELECT checksum FROM local_schema_ledger WHERE name=$1",db,tx);
        read.Parameters.AddWithValue(name);
        if(read.ExecuteScalar() is string installed)
        {
            if(installed!=checksum)throw new InvalidOperationException("Own schema "+name+" changed; explicit new schema name required");
            return;
        }
        Execute(db,tx,sql);
        using var insert=new NpgsqlCommand("INSERT INTO local_schema_ledger(name,checksum) VALUES($1,$2)",db,tx);
        insert.Parameters.AddWithValue(name);insert.Parameters.AddWithValue(checksum);insert.ExecuteNonQuery();
    }
    private static void Execute(NpgsqlConnection db,NpgsqlTransaction tx,string sql){using var cmd=new NpgsqlCommand(sql,db,tx);cmd.ExecuteNonQuery();}
}
