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

namespace Rok.CityUpgradeV286;

public sealed partial class CityUpgradeStore : IDisposable
{
	private readonly NpgsqlDataSource _data;

	private readonly CityUpgradeRules _rules;
    private readonly NativeBuildingSpeedups? _speedups;

	private readonly TimeProvider _clock;

	private readonly Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> _finish;

	internal const string JobColumns = "id,account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256";

	private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();
	public bool OwnsHospitalUpgrades => _rules.Admits(14,2);

	public CityUpgradeStore(string connection, CityUpgradeRules rules, Action<NpgsqlConnection, NpgsqlTransaction, long, long, long> finish, TimeProvider? clock = null,NativeBuildingSpeedups? speedups=null)
	{
		NpgsqlConnectionStringBuilder c = new NpgsqlConnectionStringBuilder(connection);
		if (c.Host != "127.0.0.1" || c.Port != 15432 || string.IsNullOrWhiteSpace(c.Password) || !Regex.IsMatch(c.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned authenticated loopback required");
		}
		_data = NpgsqlDataSource.Create(c.ToString());
		_rules = rules;_speedups=speedups;
		_clock = clock ?? TimeProvider.System;
		_finish = finish ?? throw new ArgumentNullException("finish");
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Exec(db, tx, "CREATE TABLE IF NOT EXISTS native_city_upgrade_v286_jobs(\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,\n account_id bigint NOT NULL REFERENCES accounts(id),character_id bigint NOT NULL REFERENCES characters(id),\n building_id text NOT NULL,type integer NOT NULL CHECK(type>0),x integer NOT NULL,y integer NOT NULL,\n from_level integer NOT NULL CHECK(from_level>=1),to_level integer NOT NULL CHECK(to_level=from_level+1),\n start_ms bigint NOT NULL,due_ms bigint NOT NULL,duration_ms bigint NOT NULL CHECK(duration_ms>=0),\n state text NOT NULL CHECK(state IN ('upgrading','completed')),rule_revision text NOT NULL,\n terms jsonb NOT NULL,terms_sha256 text NOT NULL CHECK(length(terms_sha256)=64),completed_ms bigint,\n FOREIGN KEY(character_id,building_id) REFERENCES buildings(character_id,id),\n UNIQUE(character_id,building_id,to_level),CHECK(due_ms=start_ms+duration_ms),\n CHECK((state='completed')=(completed_ms IS NOT NULL)));\nCREATE UNIQUE INDEX IF NOT EXISTS native_city_upgrade_v286_one_active ON native_city_upgrade_v286_jobs(character_id) WHERE state='upgrading';\nCREATE TABLE IF NOT EXISTS native_city_upgrade_v286_outbox(\n id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,job_id bigint NOT NULL REFERENCES native_city_upgrade_v286_jobs(id),\n character_id bigint NOT NULL REFERENCES characters(id),kind text NOT NULL CHECK(kind IN ('begin','complete')),\n payload jsonb NOT NULL,created_ms bigint NOT NULL,UNIQUE(job_id,kind));\nCREATE TABLE IF NOT EXISTS native_city_upgrade_v286_power_events(\n job_id bigint PRIMARY KEY REFERENCES native_city_upgrade_v286_jobs(id),account_id bigint NOT NULL,\n character_id bigint NOT NULL REFERENCES native_power_v105_state(character_id),observed_power bigint NOT NULL,\n old_peak bigint NOT NULL,new_peak bigint NOT NULL,components jsonb NOT NULL,\n CHECK(new_peak>=old_peak AND new_peak>=observed_power));");
		_speedups?.InitializeCity(db,tx);
        tx.Commit();
	}

	private static long N(Dictionary<string, JsonElement> r, string key)
	{
		return r[key].GetInt64();
	}

	private static int Type(string kind)
	{
		return (kind == "city_hall") ? 1 : int.Parse(kind, CultureInfo.InvariantCulture);
	}

	private static string Kind(int type)
	{
		return (type == 1) ? "city_hall" : type.ToString(CultureInfo.InvariantCulture);
	}

	private static NpgsqlCommand Cmd(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		NpgsqlCommand c = new NpgsqlCommand(sql, db, tx);
		foreach (object v in values)
		{
			c.Parameters.AddWithValue(v);
		}
		return c;
	}

	private static int Exec(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteNonQuery();
	}

	private static object? Scalar(NpgsqlConnection db, NpgsqlTransaction? tx, string sql, params object[] values)
	{
		using NpgsqlCommand c = Cmd(db, tx, sql, values);
		return c.ExecuteScalar();
	}

	private static void Own(NpgsqlConnection db, NpgsqlTransaction tx, long account, long character)
	{
		if (!(Scalar(db, tx, "SELECT id FROM characters WHERE id=$1 AND account_id=$2 FOR UPDATE", character, account) is long))
		{
			throw new UnauthorizedAccessException("Foreign city upgrade character");
		}
	}

	internal static CityUpgradeJob ReadJob(NpgsqlDataReader r)
	{
		return new CityUpgradeJob(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8), r.GetInt64(9), r.GetInt64(10), r.GetInt64(11), r.GetString(12), r.GetString(13), r.GetString(14), r.GetString(15));
	}

	private static void Event(NpgsqlConnection db, NpgsqlTransaction tx, CityUpgradeJob j, string kind, long now)
	{
		Exec(db, tx, "INSERT INTO native_city_upgrade_v286_outbox(job_id,character_id,kind,payload,created_ms) VALUES($1,$2,$3,$4::jsonb,$5)", j.Id, j.Character, kind, JsonSerializer.Serialize(j), now);
	}

	public CityUpgradeResult Begin(long account, long character, string id, bool instant, bool discount)
	{
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlTransaction tx = db.BeginTransaction();
			Own(db, tx, account, character);
            var inventory=_speedups?.Inventory.Verify(db,tx,account,character);
			// local-seckill-v1 (own rule): instant upgrade paid with gems, docs/local-rules/shop-vip.md.
			if ((instant && !LocalShopRules.SeckillBuildingUpgrades) || discount || string.IsNullOrWhiteSpace(id))
			{
				return Fail("unverified-upgrade-variant");
			}
			var shortfall = new Dictionary<string, long>();
			CityUpgradeJob previous;
			using (NpgsqlCommand c = Cmd(db, tx, "SELECT id,account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND building_id=$2 AND state='upgrading'", character, id))
			{
				using NpgsqlDataReader r = c.ExecuteReader();
				previous = (r.Read() ? ReadJob(r) : null);
			}
			if ((object)previous != null)
			{
				ValidateTerms(previous);previous=WithEffectiveDue(db,tx,previous);
				if (!(Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM buildings WHERE character_id=$1 AND id=$2 AND kind=$3 AND native_schema=0 AND level=$4 AND state=2 AND coalesce(x,0)=$5 AND coalesce(y,0)=$6 AND build_end_ms=$7)", character, id, Kind(previous.Type), previous.FromLevel, previous.X, previous.Y, previous.Deadline) is bool num) || !num)
				{
					throw new InvalidDataException("Captured pending city state changed");
				}
				tx.Commit();
				return new CityUpgradeResult(Success: true, "same-owned-pending-request", previous, Replayed: true);
			}
			List<(string, int, int, int, int, int, long)> buildings = new List<(string, int, int, int, int, int, long)>();
            var explicitCompletion=new Dictionary<string,(int? State,long? Deadline)>();
			using (NpgsqlCommand c2 = Cmd(db, tx, "SELECT id,kind,level,coalesce(state,1),coalesce(x,0),coalesce(y,0),native_schema,state,build_end_ms FROM buildings WHERE character_id=$1", character))
			{
				using NpgsqlDataReader r2 = c2.ExecuteReader();
				while (r2.Read())
				{
					buildings.Add((r2.GetString(0), Type(r2.GetString(1)), r2.GetInt32(2), r2.GetInt32(3), r2.GetInt32(4), r2.GetInt32(5), r2.GetInt64(6)));
                    explicitCompletion.Add(r2.GetString(0),(r2.IsDBNull(7)?null:r2.GetInt32(7),r2.IsDBNull(8)?null:r2.GetInt64(8)));
				}
			}
			(string, int, int, int, int, int, long)[] found = buildings.Where<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) tuple) => tuple.Id == id).ToArray();
			if (found.Length != 1)
			{
				return Fail("owned-building-absent");
			}
			(string, int, int, int, int, int, long) b = found[0];
			int to = checked(b.Item3 + 1);
            var lostLand=LostLandUpgrade(character,b.Item2,to); // local-crystal-v1 / local-amber-v1 season buildings
            var strictMilitary=NativeMilitaryPrerequisitePolicy.Applies(b.Item2,to);
            var targetCompletion=explicitCompletion[b.Item1];
            if(strictMilitary && !NativeMilitaryPrerequisitePolicy.Completed(b.Item7,b.Item3,targetCompletion.State,targetCompletion.Deadline,1))
                return Fail("unverified-building-upgrade");
			if (b.Item3 < 1 || b.Item4 != 1 || b.Item7 != 0L || buildings.Any<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) x) => x.Schema != 0) || !lostLand && !_rules.Admits(b.Item2, to))
			{
				return Fail("unverified-building-upgrade");
			}
			Dictionary<string, JsonElement> row = _rules.Row(b.Item2, to);
			// Own rule local-building-items-v1 admits the original item pair (CityUpgradeStore.ItemCosts.cs).
			if (lostLand ? LostLandUpgradeRefused(row) || instant : SpecialUpgradeRefused(row))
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
				if (type != 0L && !buildings.Any<(string, int, int, int, int, int, long)>(((string Id, int Type, int Level, int State, int X, int Y, long Schema) x) => x.Type == type && x.Level >= level && x.State == 1 &&
                    (!strictMilitary || NativeMilitaryPrerequisitePolicy.Completed(x.Schema,x.Level,explicitCompletion[x.Id].State,explicitCompletion[x.Id].Deadline,level))))
				{
					return Fail("original-prerequisite-unmet");
				}
			}
			if (!instant && (LocalBuildQueue.Current is {} queue ? queue.Full(db, tx, character) : buildings.Any<(string, int, int, int, int, int, long)>(delegate((string Id, int Type, int Level, int State, int X, int Y, long Schema) x)
			{
				int item = x.State;
				return (uint)(item - 2) <= 1u;
			}) || (Scalar(db, tx, "SELECT EXISTS(SELECT 1 FROM durable_jobs WHERE character_id=$1 AND completed_ms IS NULL AND kind IN ('building_upgrade','farm_complete')) OR EXISTS(SELECT 1 FROM native_construction_v231_jobs WHERE character_id=$1 AND state='building') OR EXISTS(SELECT 1 FROM native_hospital_upgrade_v264_jobs WHERE character_id=$1 AND state='upgrading') OR EXISTS(SELECT 1 FROM native_city_upgrade_v286_jobs WHERE character_id=$1 AND state='upgrading')", character) is bool num2 && num2)))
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
				if (cost < 0 || !(Scalar(db, tx, "SELECT amount FROM resources WHERE character_id=$1 AND kind=$2", character, kind) is long balance) || balance < cost && !instant)
				{
					return Fail("insufficient-upgrade-resources");
				}
				if (instant && balance < cost)
				{
					shortfall[kind] = cost - balance;
				}
			}
            if (lostLand && !LocalLostLandResources.Affordable(db, tx, character, row))
			{
				return Fail("insufficient-upgrade-resources");
			}
			long now = Now;
			ItemCostPlan items = null;
			if (RowItemCost(row) is { } itemCost)
			{
				var planned = PlanItemCost(db, tx, character, id, to, itemCost, instant, now);
				if (planned.Denial is { } denial)
				{
					return Fail(denial);
				}
				items = planned.Plan;
			}
			checked
			{
				long baseDuration = N(row, "BuildingTime") * 1000;
				if (baseDuration < 0)
				{
					throw new InvalidDataException("Negative original duration");
				}
				// Own rule local-research-v1: completed techniques' Building_Speed, if configured.
				double buildingSpeed = Rok.Persistence.LocalBuffs.Current?.GetBuff(db, tx, character, Rok.Persistence.LocalBuffTypes.BuildingSpeed) ?? 0;
				long duration = Rok.Persistence.LocalBuffs.ApplyRounded(baseDuration, buildingSpeed);
				// local-seckill-v1 prices the time the client shows (Building_Speed applied).
				long instantGems = instant ? InstantGems(row, shortfall, buildingSpeed) + (items?.Gems ?? 0) : 0;
				if (instant && !(Scalar(db, tx, "SELECT amount FROM resources WHERE character_id=$1 AND kind='gems'", character) is long gemBalance && gemBalance >= instantGems))
				{
					return Fail("insufficient-upgrade-resources");
				}
				// Instant: the captured (buffed) duration ends now; its start moves back.
				long start = instant ? now - duration : now;
				long due = start + duration;
				string terms = Rok.Persistence.LocalBuffs.AttachToTerms(JsonSerializer.Serialize(new
				{
					originalRow = row,
					sourceRowId = N(row, "ID"),
					schema = 0,
					type = b.Item2,
					buildingId = id,
					fromLevel = b.Item3,
					toLevel = to,
					x = b.Item5,
					y = b.Item6,
					width = N(row, "Width"),
					length = N(row, "Length"),
					costs = costs,
					durationMs = duration,
					ruleRevision = _rules.Original.Revision,
					globalHash = _rules.Original.GlobalHash,
					extensionRevision = _rules.Original.ExtensionRevision,
					extensionHash = _rules.Original.ExtensionHash,
					catalogHash = _rules.Original.CatalogHash,
					localQueueMax = 1,
					originalQueueRulesAccepted = false
				}), Rok.Persistence.LocalBuffTypes.BuildingSpeed, buildingSpeed, baseDuration, duration);
				if (items != null)
				{
					terms = WithItemTerms(terms, items);
				}
				if (instant)
				{
					terms = WithInstantTerms(terms, instantGems, shortfall);
				}
				if (lostLand)
				{
					terms = LocalLostLandResources.WithTerms(terms, row);
				}
				using JsonDocument doc = JsonDocument.Parse(terms);
				string hash = ConstructionRules.TermsHash(doc.RootElement);
				CityUpgradeJob job = null;
				// Every write below runs inside the item continuation when owned items are consumed.
				void Apply()
				{
				foreach (KeyValuePair<string, long> item3 in costs)
				{
					item3.Deconstruct(out key, out value);
					string kind2 = key;
					long cost2 = value;
					if (cost2 - shortfall.GetValueOrDefault(kind2) > 0 && Exec(db, tx, "UPDATE resources SET amount=amount-$3 WHERE character_id=$1 AND kind=$2 AND amount>=$3", character, kind2, cost2 - shortfall.GetValueOrDefault(kind2)) != 1)
					{
						throw new InvalidDataException("Owned reservation lost lock");
					}
				}
				if (lostLand)
				{
					LocalLostLandResources.Debit(db, tx, character, row, now, "city-upgrade", new { Building = id, Type = b.Item2, ToLevel = to });
				}
				if (Exec(db, tx, "UPDATE buildings SET state=2,build_end_ms=$3 WHERE character_id=$1 AND id=$2 AND kind=$4 AND native_schema=0 AND level=$5 AND state=1", character, id, due, Kind(b.Item2), b.Item3) != 1)
				{
					throw new InvalidDataException("Completed owned building changed");
				}
				using (NpgsqlCommand c3 = Cmd(db, tx, "INSERT INTO native_city_upgrade_v286_jobs(account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms,terms_sha256,completed_ms) VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$15,$12,$13::jsonb,$14,$16) RETURNING id,account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256", account, character, id, b.Item2, b.Item5, b.Item6, b.Item3, to, start, due, duration, _rules.Original.Revision, terms, hash, instant ? "completed" : "upgrading", instant ? (object)now : DBNull.Value))
				{
					using NpgsqlDataReader r3 = c3.ExecuteReader();
					if (!r3.Read())
					{
						throw new InvalidDataException("Captured job absent");
					}
					job = ReadJob(r3);
				}
				Event(db, tx, job, "begin", now);
				if (instant)
				{
					job = CompleteInstantly(db, tx, job, instantGems, terms, now);
				}
				}
				if (items is { Consumed: > 0 })
				{
					_speedups!.Inventory.Write(db, tx, ItemCommand(account, character, inventory!.Revision, now, id, b.Item2, to, items), Apply);
				}
				else
				{
					Apply();
				}
				tx.Commit();
				return new CityUpgradeResult(Success: true, "original-upgrade-started", job);
			}
		}
		CityUpgradeResult Fail(string why)
		{
			Rok.Persistence.LocalRejectionLog.Report("ApiUpgradeBuildingReq", why, building: id, extra: instant ? "seckill=true" : null);
			return new CityUpgradeResult(Success: false, why, null);
		}
	}

	private void ValidateTerms(CityUpgradeJob j)=>ValidateCapturedTerms(_rules,j);
    internal static void ValidateCapturedTerms(CityUpgradeRules _rules,CityUpgradeJob j)
	{
		using JsonDocument d = JsonDocument.Parse(j.Terms);
		JsonElement t = d.RootElement;
		Dictionary<string, JsonElement> row = _rules.Row(j.Type, j.ToLevel);
		JsonElement captured = t.GetProperty("originalRow");
		if (ConstructionRules.TermsHash(t) != j.TermsSha256 || captured.EnumerateObject().Count() != row.Count || row.Any<KeyValuePair<string, JsonElement>>((KeyValuePair<string, JsonElement> p) => !captured.TryGetProperty(p.Key, out var value) || ((p.Value.ValueKind == JsonValueKind.String) ? (value.GetString() != p.Value.GetString()) : (value.GetInt64() != p.Value.GetInt64()))))
		{
			throw new InvalidDataException("Whole captured original row changed");
		}
		if (j.FromLevel < 1 || j.ToLevel != j.FromLevel + 1 || !Rok.Persistence.LocalBuffs.MatchesTerms(t, Rok.Persistence.LocalBuffTypes.BuildingSpeed, checked(N(row, "BuildingTime") * 1000), j.Duration) || checked(j.Start + j.Duration) != j.Due || t.GetProperty("sourceRowId").GetInt64() != N(row, "ID") || t.GetProperty("schema").GetInt32() != 0 || t.GetProperty("type").GetInt32() != j.Type || t.GetProperty("buildingId").GetString() != j.Building || t.GetProperty("fromLevel").GetInt32() != j.FromLevel || t.GetProperty("toLevel").GetInt32() != j.ToLevel || t.GetProperty("x").GetInt32() != j.X || t.GetProperty("y").GetInt32() != j.Y || t.GetProperty("width").GetInt64() != N(row, "Width") || t.GetProperty("length").GetInt64() != N(row, "Length") || t.GetProperty("durationMs").GetInt64() != j.Duration || t.GetProperty("ruleRevision").GetString() != j.Revision || t.GetProperty("catalogHash").GetString() != _rules.Original.CatalogHash || !Regex.IsMatch(t.GetProperty("globalHash").GetString() ?? "", "^[a-f0-9]{64}$") || t.GetProperty("localQueueMax").GetInt32() != 1 || t.GetProperty("originalQueueRulesAccepted").GetBoolean())
		{
			throw new InvalidDataException("Captured identity/time/policy changed");
		}
		JsonElement costs = t.GetProperty("costs");
		if (costs.EnumerateObject().Count() != 4 || new(string, string)[4]
		{
			("food", "Food"),
			("wood", "Wood"),
			("stone", "Stone"),
			("gold", "Coin")
		}.Any(((string, string) p) => costs.GetProperty(p.Item1).GetInt64() != N(row, p.Item2)))
		{
			throw new InvalidDataException("Captured original costs changed");
		}
		ValidateItemTerms(row, t);
		LocalLostLandResources.Validate(row, t);
	}

	public int AdvanceDue(CancellationToken cancellation = default(CancellationToken))
	{
		long now = Now;
		List<(long, long, long)> due = new List<(long, long, long)>();
		using (NpgsqlConnection db = _data.OpenConnection())
		{
			using NpgsqlCommand c = Cmd(db, null, "SELECT account_id,character_id,id FROM native_city_upgrade_v286_jobs WHERE state='upgrading' AND ($2 OR due_ms<=$1) ORDER BY id", now,_speedups is not null);
			using NpgsqlDataReader r = c.ExecuteReader();
			while (r.Read())
			{
				due.Add((r.GetInt64(0), r.GetInt64(1), r.GetInt64(2)));
			}
		}
		// Own rule local-alliance-v1: jobs whose deadline alliance helps made due.
		if(_speedups is null)using(var helpDb=_data.OpenConnection())due.AddRange(Rok.Persistence.LocalHelpEffects.HelpedDue(helpDb,Rok.Persistence.LocalHelpEffects.City,now).Where(x=>!due.Contains(x)));
		int count = 0;
		foreach (var item in due)
		{
			cancellation.ThrowIfCancellationRequested();
			using NpgsqlConnection db2 = _data.OpenConnection();
			using NpgsqlTransaction tx = db2.BeginTransaction();
			Own(db2, tx, item.Item1, item.Item2);
			CityUpgradeJob j;
			using (NpgsqlCommand c2 = Cmd(db2, tx, "SELECT id,account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256 FROM native_city_upgrade_v286_jobs WHERE id=$1 AND character_id=$2 AND state='upgrading' FOR UPDATE", item.Item3, item.Item2))
			{
				using NpgsqlDataReader r2 = c2.ExecuteReader();
				j = (r2.Read() ? ReadJob(r2) : null);
			}
			if(j is not null){if(_speedups is not null)_speedups.Inventory.Verify(db2,tx,j.Account,j.Character);j=WithEffectiveDue(db2,tx,j);}
            if ((object)j == null || now < j.Deadline)
			{
				tx.Commit();
				continue;
			}
			CompleteLocked(db2,tx,j,now);
			tx.Commit();
			count++;
		}
		return count;
	}

    // Caller owns the character/job locks and commits the entire transaction.
    private CityUpgradeJob CompleteLocked(NpgsqlConnection db,NpgsqlTransaction tx,CityUpgradeJob j,long now)
    {
        if(j.State!="upgrading" || now<j.Deadline)throw new InvalidDataException("Pending due job required");
			ValidateTerms(j);
			if (Exec(db, tx, "UPDATE buildings SET level=$6,state=1,build_end_ms=NULL WHERE character_id=$1 AND id=$2 AND kind=$7 AND native_schema=0 AND level=$8 AND state=2 AND coalesce(x,0)=$3 AND coalesce(y,0)=$4 AND build_end_ms=$5", j.Character, j.Building, j.X, j.Y, j.Deadline, j.ToLevel, Kind(j.Type), j.FromLevel) != 1)
			{
				throw new InvalidDataException("Exact captured pending building absent");
			}
			if (Exec(db, tx, "UPDATE native_city_upgrade_v286_jobs SET state='completed',completed_ms=$2 WHERE id=$1 AND state='upgrading'", j.Id, now) != 1)
			{
				throw new InvalidDataException("Job changed");
			}
			j = j with
			{
				State = "completed"
			};
			Event(db, tx, j, "complete", now);
			_finish(db, tx, j.Account, j.Character, j.Id);
        return j;
    }

	public CityUpgradeDelivery Delivery(long account, long character, long after, bool all = false)
	{
		using NpgsqlConnection db = _data.OpenConnection();
		using NpgsqlTransaction tx = db.BeginTransaction();
		Own(db, tx, account, character);
        _speedups?.Inventory.Verify(db,tx,account,character);
		List<CityUpgradeJob> jobs = new List<CityUpgradeJob>();
		string columns = string.Join(',', from text in "id,account_id,character_id,building_id,type,x,y,from_level,to_level,start_ms,due_ms,duration_ms,state,rule_revision,terms::text,terms_sha256".Split(',')
			select (text == "terms::text") ? "j.terms::text" : ("j." + text));
		using (NpgsqlCommand c = Cmd(db, tx, "SELECT " + columns + " FROM native_city_upgrade_v286_jobs j WHERE j.character_id=$1 AND ($2 OR EXISTS(SELECT 1 FROM native_city_upgrade_v286_outbox o WHERE o.job_id=j.id AND o.kind<>'begin' AND o.id>$3)) ORDER BY j.id", character, all, after))
		{
			using NpgsqlDataReader r = c.ExecuteReader();
			while (r.Read())
			{
				jobs.Add(ReadJob(r));
			}
		}
		jobs=jobs.Select(j=>WithEffectiveDue(db,tx,j)).ToList();
        long cursor = (long)Scalar(db, tx, "SELECT coalesce(max(id),0) FROM native_city_upgrade_v286_outbox WHERE character_id=$1", character);
		tx.Commit();
		return new CityUpgradeDelivery(cursor, jobs.ToArray());
	}

	public void Dispose()
	{
		_data.Dispose();
	}
}
