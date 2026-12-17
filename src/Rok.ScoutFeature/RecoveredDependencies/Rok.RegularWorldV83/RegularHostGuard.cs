// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections;
using System.Data;
using System.IO;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.RegularWorldV83;

public static class RegularHostGuard
{
	public static void Validate()
	{
		if (Environment.GetEnvironmentVariable("ROK_RUNTIME_MODE") != "regular-world")
		{
			throw new InvalidDataException("Explicit regular-world runtime mode required.");
		}
		foreach (DictionaryEntry environmentVariable in Environment.GetEnvironmentVariables())
		{
			string name = (string)environmentVariable.Key;
			if (name.StartsWith("ROK_DIAGNOSTIC_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ROK_PREPARE_INTEGRATION_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("ROK_DUNGEON_VIEW_", StringComparison.OrdinalIgnoreCase) || name == "ROK_NATIVE_DUNGEON_FOUNDATION_PATH" || (name.StartsWith("ROK_LANDING_", StringComparison.OrdinalIgnoreCase) && name != "ROK_LANDING_ROOT"))
			{
				throw new InvalidDataException("Regular runtime cannot consume diagnostic fixture settings.");
			}
		}
		string value = Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") ?? throw new InvalidDataException("Explicit PostgreSQL required; no implicit SQLite fallback.");
		NpgsqlConnectionStringBuilder config = new NpgsqlConnectionStringBuilder(value);
		if (config.Host != "127.0.0.1" || config.Port != 15432 || !Regex.IsMatch(config.Database ?? "", "^rok_dgwt_[0-9a-f]{32}$") || string.IsNullOrEmpty(config.Password))
		{
			throw new InvalidDataException("Explicit authenticated owned loopback database required.");
		}
		using NpgsqlConnection conn = new NpgsqlConnection(value);
		conn.Open();
		using NpgsqlTransaction tx = conn.BeginTransaction(IsolationLevel.RepeatableRead);
		using (NpgsqlCommand readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", conn, tx))
		{
			readOnly.ExecuteNonQuery();
		}
		using NpgsqlCommand query = new NpgsqlCommand("SELECT count(*) FROM pg_tables WHERE schemaname LIKE 'rok_dungeon%' OR (schemaname='public' AND tablename LIKE 'native_dungeon%')", conn, tx);
		if ((long)query.ExecuteScalar() != 0)
		{
			throw new InvalidDataException("Regular candidate requires a database without diagnostic Dungeon tables.");
		}
		tx.Commit();
		Console.WriteLine("REGULAR_WORLD_GUARD_OK diagnostic-settings=absent diagnostic-tables=absent persistence=postgresql");
	}
}
