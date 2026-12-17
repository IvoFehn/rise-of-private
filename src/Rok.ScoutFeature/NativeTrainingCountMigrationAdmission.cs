using System.Security.Cryptography;

namespace Rok.TrainingV105;

// A reviewed parent-composition opt-in, not configuration/request authority.
// No public constructor, arbitrary expected expression, or caller-supplied hash.
public sealed class NativeTrainingCountMigrationAdmission
{
    public const int LedgerRevision=1002;
    public const string DdlSha256="e318b5c8cb7b9fdb74602777a45d58185cc065eb39271b2c8d2f855421dc2eab";
    public const string ExpressionSha256="f4443824b27dc253bc62060858e17a6ca92f9b0eae30b6ba30d16e6add186680";
    private NativeTrainingCountMigrationAdmission() { }
    public static NativeTrainingCountMigrationAdmission FromCoordinatorPins(string ddlPath,string expressionPath)
    {
        var ddl=File.ReadAllBytes(ddlPath);var expression=File.ReadAllBytes(expressionPath);
        if(Hash(ddl)!=DdlSha256 || expression.Length!=797 || Hash(expression)!=ExpressionSha256)
            throw new InvalidDataException("Exact coordinator-reserved1002 DDL and PostgreSQL-rendered expression pins required.");
        return new();
    }
    internal sealed record CatalogConstraint(uint Oid,uint RelationOid,string Namespace,string Name,string Type,bool Validated,short[]? Columns,string? Expression);
    internal sealed record LedgerEntry(int Revision,string Checksum);
    internal bool AuthenticateCatalog(uint relationOid,string schema,string relation,short attnum,uint attributeType,
        IReadOnlyList<CatalogConstraint> constraints,IReadOnlyList<LedgerEntry> ledger)
    {
        if(relationOid==0 || schema!="public" || relation!="native_training_v87_jobs" || attnum<=0 || attributeType!=20 ||
           ledger.Count!=1 || ledger[0].Revision!=LedgerRevision || ledger[0].Checksum!=DdlSha256 ||
           constraints.Any(c=>c.Oid==0 || c.RelationOid!=relationOid || c.Namespace!="public" || (c.Type=="c" && c.Columns is null)) ||
           constraints.Select(c=>c.Oid).Distinct().Count()!=constraints.Count)return false;
        var named=constraints.Where(c=>c.Name==NativeTrainingBuildingLimits.CountConstraint).ToArray();
        if(named.Length!=1)return false;
        var target=named[0];
        if(target.Type!="c" || !target.Validated || target.Columns is null || !target.Columns.Contains(attnum) || target.Expression is null)return false;
        var bytes=System.Text.Encoding.UTF8.GetBytes(target.Expression);
        return bytes.Length==797 && Hash(bytes)==ExpressionSha256 &&
            constraints.Count(c=>c.Type=="c" && c.Columns!.Contains(attnum))==1;
    }
    // Must remain in Begin's existing READ COMMITTED transaction after ownership
    // locks and before any resource read/debit. Success is NEVER cached.
    internal bool IsAdmitted(Npgsql.NpgsqlConnection db,Npgsql.NpgsqlTransaction tx)
    {
        if(tx.Connection!=db || db.State!=System.Data.ConnectionState.Open || tx.IsolationLevel!=System.Data.IsolationLevel.ReadCommitted)
            return false;
        try
        {
            // SUE is compatible with INSERT's ROW EXCLUSIVE, but self-exclusive:
            // serialize expanded admissions without SHARE -> INSERT upgrade cycles.
            // Order: character -> building -> jobs -> ledger table -> ledger row.
            using(var cmd=new Npgsql.NpgsqlCommand("LOCK TABLE public.native_training_v87_jobs IN SHARE UPDATE EXCLUSIVE MODE; LOCK TABLE public.schema_revisions IN SHARE UPDATE EXCLUSIVE MODE",db,tx))
                cmd.ExecuteNonQuery();
            uint relationOid=0,attributeType=0;short attnum=0;string schema="",table="";
            using(var cmd=new Npgsql.NpgsqlCommand("""
                SELECT c.oid,n.nspname,c.relname,a.attnum,a.atttypid
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                JOIN pg_catalog.pg_attribute a ON a.attrelid=c.oid
                WHERE n.nspname='public' AND c.relname='native_training_v87_jobs'
                  AND c.relkind='r' AND a.attname='unit_count' AND a.attnum>0 AND NOT a.attisdropped
                """,db,tx))
            using(var r=cmd.ExecuteReader())
            {
                if(!r.Read())return false;
                relationOid=r.GetFieldValue<uint>(0);schema=r.GetString(1);table=r.GetString(2);attnum=r.GetInt16(3);attributeType=r.GetFieldValue<uint>(4);
                if(r.Read())return false;
            }
            var constraints=new List<CatalogConstraint>();
            using(var cmd=new Npgsql.NpgsqlCommand("""
                SELECT c.oid,c.conrelid,n.nspname,c.conname,c.contype::text,c.convalidated,c.conkey,
                       pg_catalog.pg_get_expr(c.conbin,c.conrelid)
                FROM pg_catalog.pg_constraint c
                JOIN pg_catalog.pg_namespace n ON n.oid=c.connamespace
                WHERE c.conrelid=$1 ORDER BY c.oid
                """,db,tx))
            {
                cmd.Parameters.Add(new Npgsql.NpgsqlParameter{NpgsqlDbType=NpgsqlTypes.NpgsqlDbType.Oid,Value=relationOid});
                using var r=cmd.ExecuteReader();
                while(r.Read())constraints.Add(new(r.GetFieldValue<uint>(0),r.GetFieldValue<uint>(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetBoolean(5),
                    r.IsDBNull(6)?null:r.GetFieldValue<short[]>(6),r.IsDBNull(7)?null:r.GetString(7)));
            }
            var ledger=new List<LedgerEntry>();
            using(var cmd=new Npgsql.NpgsqlCommand("SELECT revision,checksum FROM public.schema_revisions WHERE revision=$1 FOR SHARE",db,tx))
            {
                cmd.Parameters.Add(new Npgsql.NpgsqlParameter{Value=LedgerRevision});
                using var r=cmd.ExecuteReader();while(r.Read())
                    ledger.Add(new(r.GetInt32(0),r.IsDBNull(1)?"":r.GetString(1)));
            }
            return AuthenticateCatalog(relationOid,schema,table,attnum,attributeType,constraints,ledger);
        }
        catch(Npgsql.PostgresException e) when(e.SqlState is "42P01" or "42703")
        {return false;} // Missing legacy table/ledger column: aborted tx disposed by Begin.
    }
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
