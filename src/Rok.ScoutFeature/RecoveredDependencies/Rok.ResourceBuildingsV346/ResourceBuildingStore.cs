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

namespace Rok.ResourceBuildingsV346;

public sealed class ResourceBuildingStore : IDisposable
{
	private readonly NpgsqlDataSource _data;

	private readonly ResourceBuildingRules _rules;

	private readonly TimeProvider _clock;

	private readonly Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> _finish;

	private const string Columns = "id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256";

	private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

	public ResourceBuildingStore(string connection, ResourceBuildingRules rules, Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> finish, TimeProvider? clock = null)
	{
		NpgsqlConnectionStringBuilder c = new NpgsqlConnectionStringBuilder(connection);
		if (c.Host != "127.0.0.1" || c.Port != 15432 || string.IsNullOrEmpty(c.Password) || !Regex.IsMatch(c.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned authenticated loopback database required");
		}
		_rules = rules;
		_clock = clock ?? TimeProvider.System;
		_finish = finish ?? throw new ArgumentNullException("finish");
		_data = NpgsqlDataSource.Create(c.ToString());
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Exec(db, tx, "CREATE TABLE IF NOT EXISTS native_resource_build_v319_jobs(\r\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,\r\n account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),\r\n building_id text NOT NULL,type integer NOT NULL CHECK(type>0),x integer NOT NULL,y integer NOT NULL,\r\n start_ms bigint NOT NULL,due_ms bigint NOT NULL,duration_ms bigint NOT NULL CHECK(duration_ms>=0),\r\n state text NOT NULL CHECK(state IN ('building','completed')),\r\n rule_revision text NOT NULL,terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64),completed_ms bigint,\r\n FOREIGN KEY(character_id,building_id) REFERENCES buildings(character_id,id),\r\n UNIQUE(character_id,building_id),CHECK(due_ms=start_ms+duration_ms),\r\n CHECK((state='completed')=(completed_ms IS NOT NULL)));\r\nCREATE UNIQUE INDEX IF NOT EXISTS native_resource_build_v319_one_active\r\n ON native_resource_build_v319_jobs(character_id) WHERE state='building';\r\nCREATE TABLE IF NOT EXISTS native_resource_build_v319_outbox(\r\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,job_id bigint NOT NULL REFERENCES native_resource_build_v319_jobs(id),\r\n character_id bigint NOT NULL REFERENCES characters(id),kind text NOT NULL CHECK(kind IN ('begin','complete')),\r\n payload jsonb NOT NULL,created_ms bigint NOT NULL,UNIQUE(job_id,kind));\r\nCREATE TABLE IF NOT EXISTS native_resource_build_v319_power_events(\r\n job_id bigint PRIMARY KEY REFERENCES native_resource_build_v319_jobs(id),\r\n account_id bigint NOT NULL,character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),\r\n observed_power bigint NOT NULL,old_peak bigint NOT NULL,new_peak bigint NOT NULL,components jsonb NOT NULL,\r\n CHECK(new_peak>=old_peak AND new_peak>=observed_power));");
		tx.Commit();
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		NpgsqlCommand c = new NpgsqlCommand(sql, db, tx);
		foreach (object v in values)
		{
			c.Parameters.AddWithValue(v);
		}
		return c;
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteNonQuery();
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteScalar();
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (!(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE", character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign construction character");
		}
	}

	private static ResourceBuildingJob Job(NpgsqlDataReader r)
	{
		return new ResourceBuildingJob(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt64(7), r.GetInt64(8), r.GetInt64(9), r.GetString(10), r.GetString(11), r.GetString(12), r.GetString(13));
	}

	private static long N(Dictionary<string, JsonElement> row, string field)
	{
		return row[field].GetInt64();
	}

	private static void Event(NpgsqlConnection db, NpgsqlTransaction tx, ResourceBuildingJob j, string kind, long now)
	{
		Exec(db, tx, "INSERT INTO native_resource_build_v319_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)", j.Id, j.Character, kind, JsonSerializer.Serialize(j), now);
	}

	public ResourceBuildingResult Begin(long account, long character, int type, int x, int y, bool instant, bool discount)
	{
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlTransaction tx = db.BeginTransaction();
			Own(db, tx, account, character);
			if (!_rules.AdmittedTypes.Contains(type) || instant || discount)
			{
				return Fail("unverified-construction-variant");
			}
			Dictionary<string, JsonElement> row = _rules.Row(type, 1);
			if (N(row, "Enable") != 1 || new string[8] { "LostLand", "TimeLimit", "Crystal", "Amber", "Gem", "ItemType1", "ItemCnt1", "NeedBagItem" }.Any((string k) => N(row, k) != 0))
			{
				return Fail("unverified-special-construction");
			}
			ResourceBuildingJob previous;
			using (NpgsqlCommand c = Cmd(db, tx, "SELECT id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_resource_build_v319_jobs WHERE character_id=$1 AND type=$2 AND x=$3 AND y=$4", character, type, x, y))
			{
				using NpgsqlDataReader r = c.ExecuteReader();
				previous = (r.Read() ? Job(r) : null);
			}
			if ((object)previous != null)
			{
				ValidateJob(previous);
				tx.Commit();
				return new ResourceBuildingResult(Success: true, "same-owned-intent", previous, Replayed: true);
			}
			List<(string, int, int, int, int, int, long)> buildings = new List<(string, int, int, int, int, int, long)>();
			using (NpgsqlCommand c2 = Cmd(db, tx, "SELECT id,kind,level,coalesce(x,0),coalesce(y,0),coalesce(state,1),native_schema FROM buildings WHERE character_id=$1", character))
			{
				using NpgsqlDataReader r2 = c2.ExecuteReader();
				while (r2.Read())
				{
					buildings.Add((r2.GetString(0), (r2.GetString(1) == "city_hall") ? 1 : int.Parse(r2.GetString(1), CultureInfo.InvariantCulture), r2.GetInt32(2), r2.GetInt32(3), r2.GetInt32(4), r2.GetInt32(5), r2.GetInt64(6)));
				}
			}
			if (buildings.Any<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple) => tuple.Schema != 0))
			{
				return Fail("unverified-city-schema");
			}
			(string, int, int, int, int, int, long) hall = buildings.SingleOrDefault<(string, int, int, int, int, int, long)>(delegate((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple)
			{
				bool flag = tuple.Type == 1;
				bool flag2 = flag;
				if (flag2)
				{
					int item2 = tuple.State;
					bool flag3 = (uint)(item2 - 1) <= 1u;
					flag2 = flag3;
				}
				return flag2;
			});
			if (hall.Item1 == null || !_rules.Limits.TryGetValue(type, out Dictionary<string, JsonElement> limit) || !limit.TryGetValue("Level_" + hall.Item3, out var max))
			{
				return Fail("original-count-limit-absent");
			}
			if (!_rules.CitySizes.TryGetValue(hall.Item3,out var citySize) || citySize<1 || citySize%2!=1)
			{
				return Fail("unverified-expanded-city-layout");
			}
			if (buildings.Count<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple) => tuple.Type == type && tuple.State != 4) >= max.GetInt32())
			{
				return Fail("building-count-limit");
			}
			for (int i = 1; i <= 3; i++)
			{
				long pt = N(row, "PreType" + i);
				long pl = N(row, "PreLevel" + i);
				if (pt == 0 != (pl == 0))
				{
					return Fail("unverified-prerequisite-pair");
				}
				if (pt > 0 && !buildings.Any<(string, int, int, int, int, int, long)>(delegate((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple)
				{
					bool flag = tuple.Type == pt && tuple.Level >= pl;
					bool flag2 = flag;
					if (flag2)
					{
						int item2 = tuple.State;
						bool flag3 = (uint)(item2 - 1) <= 1u;
						flag2 = flag3;
					}
					return flag2;
				}))
				{
					return Fail("building-prerequisite-unmet");
				}
			}
			// local-build-queue-v1 replaces the single-queue probes below when enabled.
			LocalBuildQueue? queue = LocalBuildQueue.Current;
			if (queue is not null ? !queue.Full(db, tx, character) : !buildings.Any<(string, int, int, int, int, int, long)>(delegate((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple)
			{
				int item2 = tuple.State;
				return (uint)(item2 - 2) <= 1u;
			}))
			{
				object obj = queue is not null ? false : Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building')", character);
				checked
				{
					if (!(obj is bool) || !(bool)obj)
					{
						obj = queue is not null ? false : Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND state='upgrading')", character);
						if (!(obj is bool) || !(bool)obj)
						{
							obj = queue is not null ? false : Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND state='upgrading')", character);
							if (!(obj is bool) || !(bool)obj)
							{
								obj = queue is not null ? false : Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete'))", character);
								if ((!(obj is bool) || !(bool)obj) && (queue is not null || !(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM native_resource_build_v319_jobs WHERE character_id=$1 AND state='building')", character) is bool num) || !num))
								{
									int width = (int)N(row, "Width");
									int length = (int)N(row, "Length");
									Dictionary<string, long> costs;
									string key;
									long value;
									long now;
									unchecked
									{
										if (width < 1 || length < 1 || row["ZoneX"].GetString() != "all" || x < -(citySize/2) || y < -(citySize/2) || (long)x + width > citySize/2+1 || (long)y + length > citySize/2+1)
										{
											return Fail("invalid-building-position");
										}
										foreach (var b in buildings.Where<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int X, int Y, int State, long Schema) tuple) => tuple.State != 4))
										{
											Dictionary<string, JsonElement> other = _rules.Row(b.Item2, Math.Max(b.Item3, 1));
											long ow = N(other, "Width");
											long ol = N(other, "Length");
											if (ow == 0L || ol == 0)
											{
												// City Wall (6) and Watchtower (8, original footprint 0) occupy no city cells.
												if (b.Item2 == 6 || b.Item2 == 8)
												{
													continue;
												}
												return Fail("unverified-zero-building-footprint");
											}
											(int, int) anchor = ((b.Item2 == 1) ? NativeCityGeometry.TownCenterPosition() : (b.Item4, b.Item5));
											if (x >= anchor.Item1 + ow || (long)x + (long)width <= anchor.Item1 || y >= anchor.Item2 + ol || (long)y + (long)length <= anchor.Item2)
											{
												continue;
											}
											return Fail("occupied-building-position");
										}
										costs = new(string, string)[4]
										{
											("food", "Food"),
											("wood", "Wood"),
											("stone", "Stone"),
											("gold", "Coin")
										}.ToDictionary(((string, string) p) => p.Item1, ((string, string) p) => N(row, p.Item2));
										foreach (KeyValuePair<string, long> item3 in costs)
										{
											item3.Deconstruct(out key, out value);
											string kind = key;
											long cost = value;
											if (cost < 0 || !(Scalar(db, tx, "SELECT amount FROM resources WHERE character_id=$1 AND kind=$2", character, kind) is long balance) || balance < cost)
											{
												return Fail("insufficient-construction-resources");
											}
										}
										now = Now;
									}
									long duration = N(row, "BuildingTime") * 1000;
									long due = now + duration;
									string id = "local-building-" + Guid.NewGuid().ToString("N");
									string terms = JsonSerializer.Serialize(new
									{
										originalRow = row,
										sourceRowId = N(row, "ID"),
										schema = 0,
										type = type,
										x = x,
										y = y,
										cityHallLevel = hall.Item3,
										citySize = citySize,
										width = width,
										length = length,
										costs = costs,
										durationMs = duration,
										ruleRevision = _rules.Revision,
										globalHash = _rules.GlobalHash,
										catalogHash = _rules.CatalogHash,
										localQueueMax = _rules.MaxActive,
										originalQueueRulesAccepted = false
									});
									using JsonDocument capturedTerms = JsonDocument.Parse(terms);
									string termsHash = ResourceBuildingRules.TermsHash(capturedTerms.RootElement);
									foreach (KeyValuePair<string, long> item4 in costs)
									{
										item4.Deconstruct(out key, out value);
										string kind2 = key;
										long cost2 = value;
										if (cost2 > 0 && Exec(db, tx, "UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3", character, kind2, cost2) != 1)
										{
											throw new InvalidDataException("ResourceBuilding cost reservation lost owner lock");
										}
									}
									Exec(db, tx, "INSERT INTO buildings(character_id,id,kind,level,x,y,state,build_end_ms,native_schema) VALUES($1,$2,$3,0,$4,$5,3,$6,0)", character, id, type.ToString(CultureInfo.InvariantCulture), x, y, due);
									ResourceBuildingJob job;
									using (NpgsqlCommand c3 = Cmd(db, tx, "INSERT INTO native_resource_build_v319_jobs(account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,'building',$10,$11::jsonb,$12) RETURNING id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256", account, character, id, type, x, y, now, due, duration, _rules.Revision, terms, termsHash))
									{
										using NpgsqlDataReader r3 = c3.ExecuteReader();
										if (!r3.Read())
										{
											throw new InvalidDataException("ResourceBuilding job absent");
										}
										job = Job(r3);
									}
									Event(db, tx, job, "begin", now);
									tx.Commit();
									return new ResourceBuildingResult(Success: true, "construction-started", job);
								}
							}
						}
					}
				}
			}
			return Fail("local-construction-queue-full");
		}
		ResourceBuildingResult Fail(string reason)
		{
			Rok.Persistence.LocalRejectionLog.Report("ApiNewBuildingReq", reason, type, x, y);
			return new ResourceBuildingResult(Success: false, reason, null);
		}
	}

	private void ValidateJob(ResourceBuildingJob job)
	{
		using JsonDocument doc = JsonDocument.Parse(job.Terms);
		JsonElement t = doc.RootElement;
		Dictionary<string, JsonElement> row = _rules.Row(job.Type, 1);
        // Old receipts predate captured geometry. New receipts must retain the
        // sourced boundary used at admission, independent of later Hall upgrades.
        if(t.TryGetProperty("cityHallLevel",out var hallLevel) &&
           (!_rules.CitySizes.TryGetValue(hallLevel.GetInt32(),out var size) || t.GetProperty("citySize").GetInt32()!=size ||
            job.X<-(size/2) || job.Y<-(size/2) || (long)job.X+N(row,"Width")>size/2+1 || (long)job.Y+N(row,"Length")>size/2+1))
            throw new InvalidDataException("Captured original resource-building boundary differs");
		JsonElement captured = t.GetProperty("originalRow");
		bool flag = ResourceBuildingRules.TermsHash(t) != job.TermsSha256;
		bool flag2 = flag;
		if (!flag2)
		{
			int type = job.Type;
			bool flag3 = (uint)(type - 2) <= 1u;
			flag2 = !flag3;
		}
		if (flag2 || t.GetProperty("sourceRowId").GetInt64() != N(_rules.Row(job.Type, 1), "ID") || captured.EnumerateObject().Count() != row.Count || row.Any((KeyValuePair<string, JsonElement> p) => !captured.TryGetProperty(p.Key, out var value) || ((p.Value.ValueKind == JsonValueKind.String) ? (value.GetString() != p.Value.GetString()) : (value.GetInt64() != p.Value.GetInt64()))))
		{
			throw new InvalidDataException("Stored complete original Farm/Mill row/checksum differs");
		}
		if (checked(t.GetProperty("type").GetInt32() == job.Type && t.GetProperty("x").GetInt32() == job.X && t.GetProperty("y").GetInt32() == job.Y && t.GetProperty("schema").GetInt32() == 0 && t.GetProperty("width").GetInt64() == N(row, "Width") && t.GetProperty("length").GetInt64() == N(row, "Length") && t.GetProperty("durationMs").GetInt64() == job.Duration && job.Duration == N(row, "BuildingTime") * 1000 && job.Due == job.Start + job.Duration) && !(t.GetProperty("ruleRevision").GetString() != job.Revision) && !(t.GetProperty("catalogHash").GetString() != _rules.CatalogHash))
		{
			string? text = t.GetProperty("globalHash").GetString();
			if (text != null && text.Length == 64 && t.GetProperty("localQueueMax").GetInt32() == 1 && !t.GetProperty("originalQueueRulesAccepted").GetBoolean())
			{
				JsonElement costs = t.GetProperty("costs");
				if (costs.EnumerateObject().Count() != 4 || costs.GetProperty("food").GetInt64() != N(row, "Food") || costs.GetProperty("wood").GetInt64() != N(row, "Wood") || costs.GetProperty("stone").GetInt64() != N(row, "Stone") || costs.GetProperty("gold").GetInt64() != N(row, "Coin"))
				{
					throw new InvalidDataException("Stored original Farm/Mill cost changed");
				}
				return;
			}
		}
		throw new InvalidDataException("Stored Farm/Mill captured identity/policy differs");
	}

	public int AdvanceDue(CancellationToken cancellation = default(CancellationToken))
	{
		long now = Now;
		List<(long, long, long)> due = new List<(long, long, long)>();
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlCommand c = Cmd(db, null, "SELECT account_id,character_id,id FROM native_resource_build_v319_jobs WHERE state='building' AND due_ms<=$1 ORDER BY id", now);
			using NpgsqlDataReader r = c.ExecuteReader();
			while (r.Read())
			{
				due.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
			}
			r.Close();
			// Own rule local-alliance-v1: deadlines shortened by alliance helps.
			due.AddRange(Rok.Persistence.LocalHelpEffects.HelpedDue(db, Rok.Persistence.LocalHelpEffects.Resource, now).Where(x => !due.Contains(x)));
		}
		int completed = 0;
		foreach (var d in due)
		{
			cancellation.ThrowIfCancellationRequested();
			using NpgsqlConnection db2 = _data.OpenConnection();
			using NpgsqlTransaction tx = db2.BeginTransaction();
			Own(db2, tx, d.Item1, d.Item2);
			ResourceBuildingJob job;
			using (NpgsqlCommand c2 = Cmd(db2, tx, "SELECT id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_resource_build_v319_jobs WHERE id=$1 AND character_id=$2 AND state='building' FOR UPDATE", d.Item3, d.Item2))
			{
				using NpgsqlDataReader r2 = c2.ExecuteReader();
				job = (r2.Read() ? Job(r2) : null);
			}
			if ((object)job == null || now < Effective(db2, tx, job).Due)
			{
				tx.Commit();
				continue;
			}
			ValidateJob(job);
			using JsonDocument terms = JsonDocument.Parse(job.Terms);
			JsonElement t = terms.RootElement;
			if (ResourceBuildingRules.TermsHash(t) != job.TermsSha256)
			{
				throw new InvalidDataException("Captured construction snapshot checksum changed");
			}
			bool flag = t.GetProperty("sourceRowId").GetInt64() != N(_rules.Row(job.Type, 1), "ID") || t.GetProperty("type").GetInt32() != job.Type;
			bool flag2 = flag;
			if (!flag2)
			{
				int type = job.Type;
				bool flag3 = (uint)(type - 2) <= 1u;
				flag2 = !flag3;
			}
			if (flag2 || t.GetProperty("durationMs").GetInt64() != job.Duration || job.Duration != 2000 || checked(job.Start + job.Duration) != job.Due || t.GetProperty("ruleRevision").GetString() != job.Revision || t.GetProperty("catalogHash").GetString() != _rules.CatalogHash)
			{
				throw new InvalidDataException("Stored original construction terms inconsistent");
			}
			JsonElement captured = t.GetProperty("originalRow");
			Dictionary<string, JsonElement> original = _rules.Row(job.Type, 1);
			if (captured.EnumerateObject().Count() != original.Count || original.Any((KeyValuePair<string, JsonElement> p) => !captured.TryGetProperty(p.Key, out var value) || ((p.Value.ValueKind == JsonValueKind.String) ? (value.GetString() != p.Value.GetString()) : (value.GetInt64() != p.Value.GetInt64()))))
			{
				throw new InvalidDataException("Captured original construction row changed");
			}
			if (t.GetProperty("x").GetInt32() != job.X || t.GetProperty("y").GetInt32() != job.Y || t.GetProperty("schema").GetInt32() != 0)
			{
				goto IL_042a;
			}
			string? text = t.GetProperty("globalHash").GetString();
			if (text == null || text.Length != 64 || t.GetProperty("localQueueMax").GetInt32() != 1 || t.GetProperty("originalQueueRulesAccepted").GetBoolean())
			{
				goto IL_042a;
			}
			if (Exec(db2, tx, "UPDATE buildings SET level=1,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND kind=$6 AND native_schema=0 AND level=0 AND state=3 AND x=$3 AND y=$4 AND build_end_ms=$5", job.Character, job.Building, job.X, job.Y, Effective(db2, tx, job).Due, job.Type.ToString(CultureInfo.InvariantCulture)) != 1)
			{
				throw new InvalidDataException("Exact pending construction state missing");
			}
			if (Exec(db2, tx, "UPDATE native_resource_build_v319_jobs SET state='completed',completed_ms=$2 WHERE id=$1 AND state='building'", job.Id, now) != 1)
			{
				throw new InvalidDataException("ResourceBuilding task changed");
			}
			job = job with
			{
				State = "completed"
			};
			Event(db2, tx, job, "complete", now);
			_finish(db2, tx, job.Account, job.Character, job.Id);
			tx.Commit();
			completed++;
			goto end_IL_01ad;
			IL_042a:
			throw new InvalidDataException("Captured construction identity/policy changed");
			end_IL_01ad:;
		}
		return completed;
	}

	public ResourceBuildingDelivery Delivery(long account, long character, long after, bool all = false)
	{
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Own(db, tx, account, character);
		List<ResourceBuildingJob> jobs = new List<ResourceBuildingJob>();
		using (NpgsqlCommand c = Cmd(db, tx, "SELECT " + string.Join(',', from text in "id,account_id,character_id,building_id,type,x,y,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256".Split(',')
			select (text == "terms::text") ? "j.terms::text" : ("j." + text)) + " FROM native_resource_build_v319_jobs j WHERE j.character_id=$1 AND ($2 OR EXISTS(SELECT 1 FROM native_resource_build_v319_outbox o WHERE o.job_id=j.id AND (o.kind='complete' OR o.kind LIKE 'help:%') AND o.id>$3)) ORDER BY j.id", character, all, after))
		{
			using NpgsqlDataReader r = c.ExecuteReader();
			while (r.Read())
			{
				ResourceBuildingJob job = Job(r);
				ValidateJob(job);
				jobs.Add(job);
			}
		}
		// Own rule local-alliance-v1: deliver the helped deadline of a running build.
		jobs = jobs.Select(j => j.State == "building" ? Effective(db, tx, j) : j).ToList();
		long cursor = (long)Scalar(db, tx, "SELECT coalesce(max(id),0) FROM native_resource_build_v319_outbox WHERE character_id=$1", character);
		tx.Commit();
		return new ResourceBuildingDelivery(cursor, jobs.ToArray());
	}

	// Own rule local-alliance-v1: the captured job keeps due_ms; helps shorten it.
	private static ResourceBuildingJob Effective(NpgsqlConnection db, NpgsqlTransaction tx, ResourceBuildingJob job)
	{
		long help = Rok.Persistence.LocalHelpEffects.Reduction(db, tx, Rok.Persistence.LocalHelpEffects.Resource, job.Id);
		return help > 0 ? job with { Due = checked(job.Due - help) } : job;
	}

	public void Dispose()
	{
		_data.Dispose();
	}
}
