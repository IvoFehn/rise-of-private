using System.Globalization;
using System.Text.Json;
using Npgsql;
using Rok.Persistence;

namespace Rok.PowerV131;

public sealed partial class NativePowerStore
{
    private long ProjectTechniques(NpgsqlConnection db,NpgsqlTransaction tx,long character)
    {
        if(_techniques is null)return 0;
        var inputs=new List<NativeTechniqueEffectInput>();
        using var c=new NpgsqlCommand("SELECT type,level,state,native_schema,technique_id FROM technique_states WHERE character_id=$1 ORDER BY type",db,tx);
        c.Parameters.AddWithValue(character);using(var r=c.ExecuteReader())
        while(r.Read())
        {
            if(r.GetInt64(3)!=0 || r.GetString(4)!=r.GetInt32(0).ToString(CultureInfo.InvariantCulture) || r.GetInt32(2) is not (1 or 2))
                throw new InvalidDataException("Unadmitted stored technique identity/schema/state");
            inputs.Add(new(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2)));
        }
        return _techniques.Project(inputs,0).TechniquePower;
    }

    private static void InitializeTechniquePower(NpgsqlConnection db,NpgsqlTransaction tx)
    {
        using var c=new NpgsqlCommand("""
            CREATE TABLE IF NOT EXISTS native_technique_power_events(
              job_id bigint PRIMARY KEY REFERENCES durable_jobs(id),
              research_id bigint UNIQUE NOT NULL REFERENCES technique_researches(id),
              character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),
              account_id bigint NOT NULL REFERENCES accounts(id),
              source_row_id bigint NOT NULL,from_level integer NOT NULL,to_level integer NOT NULL,
              technique_power bigint NOT NULL CHECK(technique_power>=0),
              observed_power bigint NOT NULL CHECK(observed_power>=0),
              old_peak bigint NOT NULL,new_peak bigint NOT NULL,
              components jsonb NOT NULL,rule_revision text NOT NULL,rule_sha256 text NOT NULL,
              catalogue_sha256 text NOT NULL,created_ms bigint NOT NULL,
              CHECK(to_level=from_level+1),CHECK(new_peak>=old_peak AND new_peak>=observed_power));
            """,db,tx);
        c.ExecuteNonQuery();
    }

    public void ObserveTechniqueCompletion(NpgsqlConnection db,NpgsqlTransaction tx,long character,long job,NativeBasisRules rules,long now)
    {
        // A later unrelated configuration edit must not alter or strand an
        // already captured research. Admit its frozen original terms, while
        // retaining its own revision/checksum in the atomic power journal.
        rules.RequireAcceptedClientDisplay();
        if(_techniqueRules is null || rules.Techniques is not {Schema:0,Execution.MaxActive:1,Execution.AcademyType:13,Execution.AcademySchema:0} captured ||
           captured.SourceCatalogSha256!=_techniqueRules.Techniques!.SourceCatalogSha256 ||
           captured.SourceDocumentRevision!=_techniqueRules.Techniques.SourceDocumentRevision)
            throw new InvalidDataException("Admitted captured original research terms required");
        long account,research,source;int type,from,to;
        using(var c=new NpgsqlCommand("""
            SELECT c.account_id,r.id,r.rule_row_id,r.type,r.from_level,r.to_level
            FROM durable_jobs j JOIN characters c ON c.id=j.character_id
            JOIN technique_researches r ON r.id=(j.payload->>'researchId')::bigint AND r.character_id=j.character_id
            JOIN technique_states s ON s.character_id=r.character_id AND s.technique_id=r.technique_id
            WHERE j.id=$1 AND j.character_id=$2 AND j.kind='technique_upgrade' AND j.completed_ms IS NULL
              AND j.rule_revision=$3 AND r.rule_revision=j.rule_revision AND r.completed_ms=$4
              AND r.native_schema=0 AND r.due_ms=j.due_ms AND r.due_ms<=$4
              AND s.type=r.type AND s.level=r.to_level AND s.state=1 AND s.native_schema=0
            """,db,tx))
        {
            foreach(var v in new object[]{job,character,rules.Revision,now})c.Parameters.AddWithValue(v);
            using var r=c.ExecuteReader();if(!r.Read())throw new InvalidDataException("Exact owned durable technique completion required");
            account=r.GetInt64(0);research=r.GetInt64(1);source=r.GetInt64(2);type=r.GetInt32(3);from=r.GetInt32(4);to=r.GetInt32(5);
        }
        var row=rules.Techniques!.TryTypeLevel(0,type,to);
        if(row is null || row.Id!=source)throw new InvalidDataException("Original research power source differs");
        Own(db,tx,account,character);
        var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
        using(var c=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx))
        {
            foreach(var v in new object[]{character,account,peak})c.Parameters.AddWithValue(v);
            if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned research peak missing");
        }
        using var insert=new NpgsqlCommand("""
            INSERT INTO native_technique_power_events(job_id,research_id,character_id,account_id,source_row_id,from_level,to_level,
              technique_power,observed_power,old_peak,new_peak,components,rule_revision,rule_sha256,catalogue_sha256,created_ms)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12::jsonb,$13,$14,$15,$16)
            """,db,tx);
        foreach(var v in new object[]{job,research,character,account,source,from,to,current.TechniquePower,current.Total,old,peak,
            JsonSerializer.Serialize(current),rules.Revision,rules.Sha256,rules.Techniques.SourceCatalogSha256,now})insert.Parameters.AddWithValue(v);
        if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Atomic research power event missing");
    }
}
