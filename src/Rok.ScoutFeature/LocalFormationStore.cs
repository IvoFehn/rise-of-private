using Npgsql;

public static class LocalFormationService{public static LocalFormationStore? Current{get;set;}}

// Own rule local-formation-v1: per-character formation selection of the Formation building
// (ApiGet/SetFormationSelectReq; client HeroFormationHandler.FormationSelection, used by the
// dispatch/visit pages). Commander formations live in the commander overlay (LocalCommanderStore).
public sealed class LocalFormationStore(string connection,LocalFormationRules rules):IDisposable
{
    public const string SchemaSql="""
        CREATE TABLE IF NOT EXISTS local_formation_select(
          character_id bigint PRIMARY KEY REFERENCES characters(id),formations integer[] NOT NULL,
          revision text NOT NULL,updated_ms bigint NOT NULL);
        """;
    private readonly NpgsqlDataSource _data=NpgsqlDataSource.Create(connection);
    public LocalFormationRules Rules=>rules;
    public string Connection=>connection;
    public void Dispose()=>_data.Dispose();
    public static void InitializeSchema(string connection)
    {
        using var db=new NpgsqlConnection(connection);db.Open();using var tx=db.BeginTransaction();
        using(var c=new NpgsqlCommand("SELECT pg_advisory_xact_lock(726519046)",db,tx))c.ExecuteScalar();
        using(var c=new NpgsqlCommand(SchemaSql,db,tx))c.ExecuteNonQuery();
        tx.Commit();
    }
    public int[] Selection(long account,long character)
    {
        using var db=_data.OpenConnection();
        Owner(db,null,account,character);
        using var c=new NpgsqlCommand("SELECT formations FROM local_formation_select WHERE character_id=$1",db);
        c.Parameters.AddWithValue(character);
        return c.ExecuteScalar() is int[] ids?ids:[];
    }
    public int[] SetSelection(long account,long character,IReadOnlyList<int> ids,long now)
    {
        var checkedIds=rules.Selection(ids);
        using var db=_data.OpenConnection();using var tx=db.BeginTransaction();
        Owner(db,tx,account,character);
        using(var c=new NpgsqlCommand("""
            INSERT INTO local_formation_select(character_id,formations,revision,updated_ms) VALUES($1,$2,$3,$4)
            ON CONFLICT(character_id) DO UPDATE SET formations=excluded.formations,revision=excluded.revision,updated_ms=excluded.updated_ms
            """,db,tx))
        {
            c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(checkedIds);c.Parameters.AddWithValue(rules.Settings.Revision);c.Parameters.AddWithValue(now);
            c.ExecuteNonQuery();
        }
        tx.Commit();return checkedIds;
    }
    // Highest finished Formation building level of the character.
    public int BuildingLevel(long account,long character)
    {
        using var db=_data.OpenConnection();
        Owner(db,null,account,character);
        using var c=new NpgsqlCommand("SELECT coalesce(max(level),0) FROM buildings WHERE character_id=$1 AND kind=$2",db);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(rules.Settings.BuildingType.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return Convert.ToInt32(c.ExecuteScalar());
    }
    private static void Owner(NpgsqlConnection db,NpgsqlTransaction? tx,long account,long character)
    {
        using var c=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM characters WHERE id=$1 AND account_id=$2)",db,tx);
        c.Parameters.AddWithValue(character);c.Parameters.AddWithValue(account);
        if(c.ExecuteScalar() is not true)throw new UnauthorizedAccessException("Character does not belong to the account");
    }
}
