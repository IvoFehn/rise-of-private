// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using Npgsql;
using Rok.ConstructionV231;

namespace Rok.HospitalUpgradeV264;

public sealed class HospitalUpgradeStore : IDisposable
{
	private readonly NpgsqlDataSource _data;

	private readonly ConstructionRules _rules;

	private readonly TimeProvider _clock;

	private readonly Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> _finish;

	private const string Columns = "id,account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256";

	private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

	public HospitalUpgradeStore(string connection, ConstructionRules rules, Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> finish, TimeProvider? clock = null)
	{
		NpgsqlConnectionStringBuilder c = new NpgsqlConnectionStringBuilder(connection);
		if (c.Host != "127.0.0.1" || c.Port != 15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned authenticated loopback database required");
		}
		_data = NpgsqlDataSource.Create(c.ToString());
		_rules = rules;
		_clock = clock ?? TimeProvider.System;
		_finish = finish ?? throw new ArgumentNullException("finish");
		Dictionary<string, JsonElement> row = _rules.Row(14, 2);
		if (!rules.AdmittedTypes.SequenceEqual(new int[1] { 14 }) || rules.MaxActive != 1 || N(row, "ID") != 1402 || N(row, "Schema") != 0L || N(row, "Food") != 2000 || N(row, "Wood") != 2000 || N(row, "BuildingTime") != 24 || N(row, "Power") != 13 || N(row, "Width") != 5 || N(row, "Length") != 5)
		{
			throw new InvalidDataException("Exact independently read Hospital1402 terms required");
		}
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Exec(db, tx, "CREATE TABLE IF NOT EXISTS native_hospital_upgrade_v264_jobs(\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,\n account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),\n building_id text NOT NULL,x integer NOT NULL,y integer NOT NULL,\n from_level integer NOT NULL CHECK(from_level=1),to_level integer NOT NULL CHECK(to_level=2),\n start_ms bigint NOT NULL,due_ms bigint NOT NULL,duration_ms bigint NOT NULL CHECK(duration_ms=24000),\n state text NOT NULL CHECK(state IN ('upgrading','completed')),rule_revision text NOT NULL,\n terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64),completed_ms bigint,\n FOREIGN KEY(character_id,building_id) REFERENCES buildings(character_id,id),\n UNIQUE(character_id,building_id,to_level),CHECK(due_ms=start_ms+duration_ms),\n CHECK((state='completed')=(completed_ms IS NOT NULL)));\nCREATE UNIQUE INDEX IF NOT EXISTS native_hospital_upgrade_v264_one_active\n ON native_hospital_upgrade_v264_jobs(character_id) WHERE state='upgrading';\nCREATE TABLE IF NOT EXISTS native_hospital_upgrade_v264_outbox(\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,job_id bigint NOT NULL REFERENCES native_hospital_upgrade_v264_jobs(id),\n character_id bigint NOT NULL REFERENCES characters(id),kind text NOT NULL CHECK(kind IN ('begin','complete')),\n payload jsonb NOT NULL,created_ms bigint NOT NULL,UNIQUE(job_id,kind));\nCREATE TABLE IF NOT EXISTS native_hospital_upgrade_v264_power_events(\n job_id bigint PRIMARY KEY REFERENCES native_hospital_upgrade_v264_jobs(id),account_id bigint NOT NULL,\n character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),observed_power bigint NOT NULL,\n old_peak bigint NOT NULL,new_peak bigint NOT NULL,components jsonb NOT NULL,\n CHECK(new_peak>=old_peak AND new_peak>=observed_power));");
		tx.Commit();
	}

	private static long N(Dictionary<string, JsonElement> row, string name)
	{
		return row[name].GetInt64();
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		NpgsqlCommand cmd = new NpgsqlCommand(sql, db, tx);
		foreach (object value in values)
		{
			cmd.Parameters.AddWithValue(value);
		}
		return cmd;
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		using NpgsqlCommand cmd = Cmd(db, tx, sql, values);
		return cmd.ExecuteNonQuery();
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		using NpgsqlCommand cmd = Cmd(db, tx, sql, values);
		return cmd.ExecuteScalar();
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (!(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE", character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign Hospital upgrade character");
		}
	}

	private static HospitalUpgradeJob Job(NpgsqlDataReader r)
	{
		return new HospitalUpgradeJob(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt64(8), r.GetInt64(9), r.GetInt64(10), r.GetString(11), r.GetString(12), r.GetString(13), r.GetString(14));
	}

	private static void Event(NpgsqlConnection db, NpgsqlTransaction tx, HospitalUpgradeJob job, string kind, long now)
	{
		Exec(db, tx, "INSERT INTO native_hospital_upgrade_v264_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)", job.Id, job.Character, kind, JsonSerializer.Serialize(job), now);
	}

	public HospitalUpgradeResult Begin(long account, long character, string id, bool instant, bool discount)
	{
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlTransaction tx = db.BeginTransaction();
			Own(db, tx, account, character);
			if (instant || discount || string.IsNullOrWhiteSpace(id))
			{
				return Fail("unverified-upgrade-variant");
			}
			HospitalUpgradeJob previous;
			using (NpgsqlCommand cmd = Cmd(db, tx, "SELECT id,account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND building_id=$2", character, id))
			{
				using NpgsqlDataReader reader = cmd.ExecuteReader();
				previous = (reader.Read() ? Job(reader) : null);
			}
			if ((object)previous != null && previous.State == "upgrading")
			{
				ValidateTerms(previous);
				if (!(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND kind='14' AND native_schema=0 AND level=1 AND state=2 AND x=$3 AND y=$4 AND build_end_ms=$5)", character, id, previous.X, previous.Y, previous.Due) is bool num) || !num)
				{
					throw new InvalidDataException("Captured pending Hospital state changed");
				}
				tx.Commit();
				return new HospitalUpgradeResult(Success: true, "same-owned-pending-request", previous, Replayed: true);
			}
			if ((object)previous != null)
			{
				return Fail("unverified-next-upgrade-level");
			}
			List<(string, int, int, int, int, int, long)> buildings = new List<(string, int, int, int, int, int, long)>();
			using (NpgsqlCommand cmd2 = Cmd(db, tx, "SELECT id,kind,level,coalesce(state,1),coalesce(x,0),coalesce(y,0),native_schema FROM buildings WHERE character_id=$1", character))
			{
				using NpgsqlDataReader r = cmd2.ExecuteReader();
				while (r.Read())
				{
					buildings.Add((r.GetString(0), (r.GetString(1) == "city_hall") ? 1 : int.Parse(r.GetString(1), CultureInfo.InvariantCulture), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt64(6)));
				}
			}
			(string, int, int, int, int, int, long)[] matches = buildings.Where<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) b) => b.Id == id).ToArray();
			if (matches.Length != 1)
			{
				return Fail("owned-building-absent");
			}
			(string, int, int, int, int, int, long) building = matches[0];
			if (building.Item2 != 14 || building.Item3 != 1 || building.Item4 != 1 || building.Item7 != 0L || buildings.Any<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) b) => b.Schema != 0))
			{
				return Fail("unverified-building-upgrade");
			}
			Dictionary<string, JsonElement> row = _rules.Row(14, 2);
			if (N(row, "Enable") != 1 || new string[8] { "LostLand", "TimeLimit", "Crystal", "Amber", "Gem", "ItemType1", "ItemCnt1", "NeedBagItem" }.Any((string k) => N(row, k) != 0))
			{
				return Fail("unverified-special-upgrade");
			}
			for (int i = 1; i <= 3; i++)
			{
				long type = N(row, "PreType" + i);
				long level = N(row, "PreLevel" + i);
				if (type == 0 != (level == 0))
				{
					throw new InvalidDataException("Ambiguous original prerequisite");
				}
				if (type != 0L && !buildings.Any<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) b) => b.Type == type && b.Level >= level && b.State == 1))
				{
					return Fail("original-prerequisite-unmet");
				}
			}
			if (LocalBuildQueue.Current is {} queue ? queue.Full(db, tx, character) : buildings.Any<(string, int, int, int, int, int, long)>(delegate((string Id, int Type, int Level, int State, int X, int Y, long Schema) b)
			{
				int item = b.State;
				return (uint)(item - 2) <= 1u;
			}) || (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete')) OR EXISTS(SELECT 1 FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building') OR EXISTS(SELECT 1 FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND state='upgrading')", character) is bool num2 && num2))
			{
				return Fail("local-single-construction-queue-full");
			}
			Dictionary<string, long> costs = new(string, string)[4]
			{
				("food", "Food"),
				("wood", "Wood"),
				("stone", "Stone"),
				("gold", "Coin")
			}.ToDictionary(((string, string) x) => x.Item1, ((string, string) x) => N(row, x.Item2));
			string key;
			long value;
			foreach (KeyValuePair<string, long> item2 in costs)
			{
				item2.Deconstruct(out key, out value);
				string kind = key;
				long cost = value;
				if (cost < 0 || !(Scalar(db, tx, "SELECT amount FROM resources WHERE character_id=$1 AND kind=$2", character, kind) is long balance) || balance < cost)
				{
					return Fail("insufficient-upgrade-resources");
				}
			}
			long now = Now;
			checked
			{
				long duration = N(row, "BuildingTime") * 1000;
				long due = now + duration;
				string terms = JsonSerializer.Serialize(new
				{
					originalRow = row,
					sourceRowId = N(row, "ID"),
					schema = 0,
					type = 14,
					buildingId = id,
					fromLevel = 1,
					toLevel = 2,
					x = building.Item5,
					y = building.Item6,
					width = N(row, "Width"),
					length = N(row, "Length"),
					costs = costs,
					durationMs = duration,
					ruleRevision = _rules.Revision,
					globalHash = _rules.GlobalHash,
					catalogHash = _rules.CatalogHash,
					localQueueMax = 1,
					originalQueueRulesAccepted = false
				});
				using JsonDocument doc = JsonDocument.Parse(terms);
				string hash = ConstructionRules.TermsHash(doc.RootElement);
				foreach (KeyValuePair<string, long> item3 in costs)
				{
					item3.Deconstruct(out key, out value);
					string kind2 = key;
					long cost2 = value;
					if (cost2 > 0 && Exec(db, tx, "UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3", character, kind2, cost2) != 1)
					{
						throw new InvalidDataException("Upgrade reservation lost owned character lock");
					}
				}
				if (Exec(db, tx, "UPDATE buildings SET state=2,build_end_ms=$3 WHERE character_id=$1 AND id=$2 AND kind='14' AND native_schema=0 AND level=1 AND state=1", character, id, due) != 1)
				{
					throw new InvalidDataException("Exact completed Hospital1 changed");
				}
				HospitalUpgradeJob job;
				using (NpgsqlCommand cmd3 = Cmd(db, tx, "INSERT INTO native_hospital_upgrade_v264_jobs(account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES($1,$2,$3,$4,$5,1,2,$6,$7,$8,'upgrading',$9,$10::jsonb,$11) RETURNING id,account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256", account, character, id, building.Item5, building.Item6, now, due, duration, _rules.Revision, terms, hash))
				{
					using NpgsqlDataReader r2 = cmd3.ExecuteReader();
					if (!r2.Read())
					{
						throw new InvalidDataException("Captured upgrade missing");
					}
					job = Job(r2);
				}
				Event(db, tx, job, "begin", now);
				tx.Commit();
				return new HospitalUpgradeResult(Success: true, "original-upgrade-started", job);
			}
		}
		HospitalUpgradeResult Fail(string reason)
		{
			Rok.Persistence.LocalRejectionLog.Report("ApiUpgradeBuildingReq", reason, 14, building: id);
			return new HospitalUpgradeResult(Success: false, reason, null);
		}
	}

	private void ValidateTerms(HospitalUpgradeJob job)
	{
		using JsonDocument doc = JsonDocument.Parse(job.Terms);
		JsonElement t = doc.RootElement;
		Dictionary<string, JsonElement> row = _rules.Row(14, 2);
		JsonElement captured = t.GetProperty("originalRow");
		if (ConstructionRules.TermsHash(t) != job.TermsSha256 || captured.EnumerateObject().Count() != row.Count || row.Any((KeyValuePair<string, JsonElement> p) => !captured.TryGetProperty(p.Key, out var value) || ((p.Value.ValueKind == JsonValueKind.String) ? (value.GetString() != p.Value.GetString()) : (value.GetInt64() != p.Value.GetInt64()))))
		{
			throw new InvalidDataException("Captured entire original Hospital1402 row changed");
		}
		if (job.FromLevel != 1 || job.ToLevel != 2 || job.Duration != 24000 || checked(job.Start + job.Duration) != job.Due || t.GetProperty("sourceRowId").GetInt64() != 1402 || t.GetProperty("schema").GetInt32() != 0 || t.GetProperty("type").GetInt32() != 14 || t.GetProperty("buildingId").GetString() != job.Building || t.GetProperty("fromLevel").GetInt32() != job.FromLevel || t.GetProperty("toLevel").GetInt32() != job.ToLevel || t.GetProperty("x").GetInt32() != job.X || t.GetProperty("y").GetInt32() != job.Y || t.GetProperty("width").GetInt64() != 5 || t.GetProperty("length").GetInt64() != 5 || t.GetProperty("durationMs").GetInt64() != 24000 || t.GetProperty("ruleRevision").GetString() != job.Revision || t.GetProperty("catalogHash").GetString() != _rules.CatalogHash || !Regex.IsMatch(t.GetProperty("globalHash").GetString() ?? "", "^[a-f0-9]{64}$") || t.GetProperty("localQueueMax").GetInt32() != 1 || t.GetProperty("originalQueueRulesAccepted").GetBoolean())
		{
			throw new InvalidDataException("Captured Hospital identity/deadline/policy changed");
		}
		JsonElement costs = t.GetProperty("costs");
		if (costs.EnumerateObject().Count() != 4 || costs.GetProperty("food").GetInt64() != 2000 || costs.GetProperty("wood").GetInt64() != 2000 || costs.GetProperty("stone").GetInt64() != 0L || costs.GetProperty("gold").GetInt64() != 0)
		{
			throw new InvalidDataException("Captured original upgrade costs changed");
		}
	}

	public int AdvanceDue(CancellationToken cancellation = default(CancellationToken))
	{
		long now = Now;
		List<(long, long, long)> due = new List<(long, long, long)>();
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlCommand cmd = Cmd(db, null, "SELECT account_id,character_id,id FROM native_hospital_upgrade_v264_jobs WHERE state='upgrading' AND due_ms<=$1 ORDER BY id", now);
			using NpgsqlDataReader r = cmd.ExecuteReader();
			while (r.Read())
			{
				due.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
			}
		}
		int count = 0;
		foreach (var item in due)
		{
			cancellation.ThrowIfCancellationRequested();
			using NpgsqlConnection db2 = _data.OpenConnection();
			using NpgsqlTransaction tx = db2.BeginTransaction();
			Own(db2, tx, item.Item1, item.Item2);
			HospitalUpgradeJob job;
			using (NpgsqlCommand cmd2 = Cmd(db2, tx, "SELECT id,account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_hospital_upgrade_v264_jobs WHERE id=$1 AND character_id=$2 AND state='upgrading' FOR UPDATE", item.Item3, item.Item2))
			{
				using NpgsqlDataReader r2 = cmd2.ExecuteReader();
				job = (r2.Read() ? Job(r2) : null);
			}
			if ((object)job == null || now < job.Due)
			{
				tx.Commit();
				continue;
			}
			ValidateTerms(job);
			if (Exec(db2, tx, "UPDATE buildings SET level=2,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND kind='14' AND native_schema=0 AND level=1 AND state=2 AND x=$3 AND y=$4 AND build_end_ms=$5", job.Character, job.Building, job.X, job.Y, job.Due) != 1)
			{
				throw new InvalidDataException("Exact pending Hospital1 upgrade missing");
			}
			if (Exec(db2, tx, "UPDATE native_hospital_upgrade_v264_jobs SET state='completed',completed_ms=$2 WHERE id=$1 AND state='upgrading'", job.Id, now) != 1)
			{
				throw new InvalidDataException("Upgrade job changed");
			}
			job = job with
			{
				State = "completed"
			};
			Event(db2, tx, job, "complete", now);
			_finish(db2, tx, job.Account, job.Character, job.Id);
			tx.Commit();
			count++;
		}
		return count;
	}

	public HospitalUpgradeDelivery Delivery(long account, long character, long after, bool all = false)
	{
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Own(db, tx, account, character);
		List<HospitalUpgradeJob> jobs = new List<HospitalUpgradeJob>();
		string columns = string.Join(',', from c in "id,account_id,character_id,building_id,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256".Split(',')
			select (c == "terms::text") ? "j.terms::text" : ("j." + c));
		using (NpgsqlCommand cmd = Cmd(db, tx, "SELECT " + columns + " FROM native_hospital_upgrade_v264_jobs j WHERE j.character_id=$1 AND ($2 OR EXISTS(SELECT 1 FROM native_hospital_upgrade_v264_outbox o WHERE o.job_id=j.id AND o.kind='complete' AND o.id>$3)) ORDER BY j.id", character, all, after))
		{
			using NpgsqlDataReader r = cmd.ExecuteReader();
			while (r.Read())
			{
				jobs.Add(Job(r));
			}
		}
		long cursor = (long)Scalar(db, tx, "SELECT coalesce(max(id),0) FROM native_hospital_upgrade_v264_outbox WHERE character_id=$1", character);
		tx.Commit();
		return new HospitalUpgradeDelivery(cursor, jobs.ToArray());
	}

	public void Dispose()
	{
		_data.Dispose();
	}
}
