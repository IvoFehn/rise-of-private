using Npgsql;
using System.Text.Json;

namespace Rok.PowerV131;

public sealed partial class NativePowerStore
{
 // Called inside the exact construction completion transaction. A failure here
 // rolls back building, task, outbox and peak together.
 public void ObserveConstruction(NpgsqlConnection db,NpgsqlTransaction tx,long account,long character,long job)
 {
  Own(db,tx,account,character);
  using(var c=new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_construction_v231_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id WHERE j.id=$1 AND j.account_id=$2 AND j.character_id=$3 AND (j.type IN (14,28,10) OR (j.type=11 AND $4) OR (j.type=12 AND $7 AND j.terms->>'extensionRevision'='native-siege-workshop-t1-r1' AND j.terms->>'extensionHash' ~ '^[a-f0-9]{64}$') OR (j.type=ANY($8) AND j.terms->>'catalogHash'=$6 AND j.terms->>'extensionHash' ~ '^[a-f0-9]{64}$' AND j.duration_ms=2000 AND j.terms->>'durationMs'='2000') OR ($9 AND j.terms->>'localRevision' LIKE 'local-game-%' AND j.terms->>'catalogHash'=$6)) AND j.state='completed' AND b.kind=j.type::text AND b.level=1 AND b.state=1 AND b.native_schema=0 AND j.terms->>'sourceRowId'=(j.type*100+1)::text AND (j.type NOT IN (11,12) OR (j.rule_revision=$5 AND j.terms->>'ruleRevision'=$5 AND j.terms->>'catalogHash'=$6 AND j.duration_ms=2000 AND j.terms->>'durationMs'='2000')))",db,tx))
  {
   foreach(var v in new[]{job,account,character})c.Parameters.AddWithValue(v);
   c.Parameters.AddWithValue(_archeryAdmitted);c.Parameters.AddWithValue(_revision);c.Parameters.AddWithValue(_constructionCatalogHash);
   c.Parameters.AddWithValue(_siegeAdmitted);c.Parameters.AddWithValue(_shopConstructionTypes);
   c.Parameters.AddWithValue(LocalGameRules.Current is {AllOrdinaryBuildings:true});
   if(c.ExecuteScalar() is not true)throw new InvalidDataException("Exact owned admitted original building completion required before power booking");
  }
  var current=Project(db,tx,character);var old=GetPeak(db,tx,account,character);var peak=Math.Max(old,current.Total);
  using(var c=new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2",db,tx))
  {
   foreach(var v in new[]{character,account,peak})c.Parameters.AddWithValue(v);
   if(c.ExecuteNonQuery()!=1)throw new InvalidDataException("Owned construction peak missing");
  }
  using var insert=new NpgsqlCommand("INSERT INTO native_construction_v231_power_events(job_id,account_id,character_id,observed_power,old_peak,new_peak,components) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb)",db,tx);
  foreach(var v in new object[]{job,account,character,current.Total,old,peak,JsonSerializer.Serialize(current)})insert.Parameters.AddWithValue(v);
  if(insert.ExecuteNonQuery()!=1)throw new InvalidDataException("Atomic construction power journal missing");
 }
}
