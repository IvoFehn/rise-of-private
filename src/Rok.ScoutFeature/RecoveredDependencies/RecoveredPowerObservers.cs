// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System.Text.Json;
using Npgsql;
namespace Rok.PowerV131;
// Reconstructed from sealed Hall4 DLL; requires new component/native acceptance.
public sealed partial class NativePowerStore
{
	public void ObserveResourceBuilding(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, long job)
	{
		Own(db, tx, account, character);
		using (NpgsqlCommand c = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_resource_build_v319_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id WHERE j.id=$1 AND j.account_id=$2 AND j.character_id=$3 AND j.type IN (2,3) AND j.state='completed' AND b.kind=j.type::text AND b.level=1 AND b.state=1 AND b.native_schema=0 AND j.terms->>'sourceRowId'=(j.type*100+1)::text)", db, tx))
		{
			long[] array = new long[3] { job, account, character };
			foreach (long v in array)
			{
				c.Parameters.AddWithValue(v);
			}
			if (!(c.ExecuteScalar() is bool num) || !num)
			{
				throw new InvalidDataException("Exact owned Farm/Mill1 completion required before power booking");
			}
		}
		PowerSnapshot current = Project(db, tx, character);
		long old = GetPeak(db, tx, account, character);
		long peak = Math.Max(old, current.Total);
		using (NpgsqlCommand c2 = new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2", db, tx))
		{
			long[] array2 = new long[3] { character, account, peak };
			foreach (long v2 in array2)
			{
				c2.Parameters.AddWithValue(v2);
			}
			if (c2.ExecuteNonQuery() != 1)
			{
				throw new InvalidDataException("Owned construction peak missing");
			}
		}
		using NpgsqlCommand insert = new NpgsqlCommand("INSERT INTO native_resource_build_v319_power_events(job_id,account_id,character_id,observed_power,old_peak,new_peak,components) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb)", db, tx);
		object[] array3 = new object[7]
		{
			job,
			account,
			character,
			current.Total,
			old,
			peak,
			JsonSerializer.Serialize(current)
		};
		foreach (object v3 in array3)
		{
			insert.Parameters.AddWithValue(v3);
		}
		if (insert.ExecuteNonQuery() != 1)
		{
			throw new InvalidDataException("Atomic construction power journal missing");
		}
	}

	public void ObserveCityUpgrade(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, long job)
	{
		Own(db, tx, account, character);
		using (NpgsqlCommand cmd = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_city_upgrade_v286_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id WHERE j.id=$1 AND j.account_id=$2 AND j.character_id=$3 AND j.state='completed' AND b.kind=CASE WHEN j.type=1 THEN 'city_hall' ELSE j.type::text END AND b.level=j.to_level AND b.state=1 AND b.native_schema=0 AND j.terms->>'type'=j.type::text AND j.terms->>'toLevel'=j.to_level::text)", db, tx))
		{
			long[] array = new long[3] { job, account, character };
			foreach (long value in array)
			{
				cmd.Parameters.AddWithValue(value);
			}
			if (!(cmd.ExecuteScalar() is bool num) || !num)
			{
				throw new InvalidDataException("Exact owned city upgrade completion required");
			}
		}
		PowerSnapshot current = Project(db, tx, character);
		long old = GetPeak(db, tx, account, character);
		long peak = Math.Max(old, current.Total);
		using (NpgsqlCommand cmd2 = new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2", db, tx))
		{
			long[] array2 = new long[3] { character, account, peak };
			foreach (long value2 in array2)
			{
				cmd2.Parameters.AddWithValue(value2);
			}
			if (cmd2.ExecuteNonQuery() != 1)
			{
				throw new InvalidDataException("Owned city peak missing");
			}
		}
		using NpgsqlCommand insert = new NpgsqlCommand("INSERT INTO native_city_upgrade_v286_power_events(job_id,account_id,character_id,observed_power,old_peak,new_peak,components) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb)", db, tx);
		object[] array3 = new object[7]
		{
			job,
			account,
			character,
			current.Total,
			old,
			peak,
			JsonSerializer.Serialize(current)
		};
		foreach (object value3 in array3)
		{
			insert.Parameters.AddWithValue(value3);
		}
		if (insert.ExecuteNonQuery() != 1)
		{
			throw new InvalidDataException("Atomic city upgrade power journal missing");
		}
	}

	public void ObserveHospitalUpgrade(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character, long job)
	{
		Own(db, tx, account, character);
		using (NpgsqlCommand cmd = new NpgsqlCommand("SELECT EXISTS(SELECT 1 FROM native_hospital_upgrade_v264_jobs j JOIN buildings b ON b.character_id=j.character_id AND b.id=j.building_id WHERE j.id=$1 AND j.account_id=$2 AND j.character_id=$3 AND j.from_level=1 AND j.to_level=2 AND j.state='completed' AND b.kind='14' AND b.level=2 AND b.state=1 AND b.native_schema=0 AND j.terms->>'sourceRowId'='1402')", db, tx))
		{
			long[] array = new long[3] { job, account, character };
			foreach (long value in array)
			{
				cmd.Parameters.AddWithValue(value);
			}
			if (!(cmd.ExecuteScalar() is bool num) || !num)
			{
				throw new InvalidDataException("Exact owned Hospital1->2 completion required");
			}
		}
		PowerSnapshot current = Project(db, tx, character);
		long old = GetPeak(db, tx, account, character);
		long peak = Math.Max(old, current.Total);
		using (NpgsqlCommand cmd2 = new NpgsqlCommand("UPDATE native_power_v105_state SET peak=$3 WHERE character_id=$1 AND account_id=$2", db, tx))
		{
			long[] array2 = new long[3] { character, account, peak };
			foreach (long value2 in array2)
			{
				cmd2.Parameters.AddWithValue(value2);
			}
			if (cmd2.ExecuteNonQuery() != 1)
			{
				throw new InvalidDataException("Owned upgrade peak missing");
			}
		}
		using NpgsqlCommand insert = new NpgsqlCommand("INSERT INTO native_hospital_upgrade_v264_power_events(job_id,account_id,character_id,observed_power,old_peak,new_peak,components) VALUES($1,$2,$3,$4,$5,$6,$7::jsonb)", db, tx);
		object[] array3 = new object[7]
		{
			job,
			account,
			character,
			current.Total,
			old,
			peak,
			JsonSerializer.Serialize(current)
		};
		foreach (object value3 in array3)
		{
			insert.Parameters.AddWithValue(value3);
		}
		if (insert.ExecuteNonQuery() != 1)
		{
			throw new InvalidDataException("Atomic upgrade power journal missing");
		}
	}
}
