// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Npgsql;

namespace Rok.Progression;

public static class NativeHeroTalentPowerObservers
{
	private sealed class Registration(string key, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string> observer) : IDisposable
	{
		public void Dispose()
		{
			((ICollection<KeyValuePair<string, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string>>>)Entries).Remove(new KeyValuePair<string, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string>>(key, observer));
		}
	}

	private static readonly ConcurrentDictionary<string, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string>> Entries = new ConcurrentDictionary<string, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string>>();

	private static string Key(string connection)
	{
		NpgsqlConnectionStringBuilder npgsqlConnectionStringBuilder = new NpgsqlConnectionStringBuilder(connection);
		if (npgsqlConnectionStringBuilder.Host != "127.0.0.1" || npgsqlConnectionStringBuilder.Port != 15432 || string.IsNullOrWhiteSpace(npgsqlConnectionStringBuilder.Password) || !Regex.IsMatch(npgsqlConnectionStringBuilder.Database ?? "", "^rok_dgwt_[a-f0-9]{32}$"))
		{
			throw new ArgumentException("Owned loopback power observer connection required");
		}
		return npgsqlConnectionStringBuilder.Host + ":" + npgsqlConnectionStringBuilder.Port + ":" + npgsqlConnectionStringBuilder.Database + ":" + npgsqlConnectionStringBuilder.Username;
	}

	public static IDisposable Register(string connection, Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string> observer)
	{
		string key = Key(connection);
		ArgumentNullException.ThrowIfNull(observer, "observer");
		if (!Entries.TryAdd(key, observer))
		{
			throw new InvalidOperationException("Owned database already has a power observer");
		}
		return new Registration(key, observer);
	}

	internal static Action<NpgsqlConnection, NpgsqlTransaction, long, long, string, string, string, string>? Resolve(string connection)
	{
		NpgsqlConnectionStringBuilder npgsqlConnectionStringBuilder = new NpgsqlConnectionStringBuilder(connection);
		return Entries.GetValueOrDefault(npgsqlConnectionStringBuilder.Host + ":" + npgsqlConnectionStringBuilder.Port + ":" + npgsqlConnectionStringBuilder.Database + ":" + npgsqlConnectionStringBuilder.Username);
	}
}
