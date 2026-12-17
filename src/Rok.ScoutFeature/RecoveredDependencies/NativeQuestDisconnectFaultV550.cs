// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using Npgsql;
using Rok.Inventory;
using Rok.Progression;

public sealed class NativeQuestDisconnectFaultV550
{
	private readonly string? _receipt;

	private int _taken;

	public NativeQuestDisconnectFaultV550()
	{
		string path = Environment.GetEnvironmentVariable("ROK_NATIVE_QUEST_CUT_RECEIPT");
		if (!string.IsNullOrEmpty(path))
		{
			path = Path.GetFullPath(path);
			string dir = Path.GetDirectoryName(path);
			if (!string.Equals(Path.GetDirectoryName(dir), Path.GetFullPath("../ROK_Local_Test"), StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(dir).StartsWith("evidence-v", StringComparison.Ordinal) || !Directory.Exists(dir) || File.Exists(path))
			{
				throw new InvalidDataException("Fresh dedicated local fault receipt required");
			}
			_receipt = path;
		}
	}

	private static string Hash(JsonElement e)
	{
		return NativeItemDocumentCodec.Hash(NativeHeroXpRules.Canonical(e.GetRawText()));
	}

	public bool TryCut(TcpClient client, VersionedProtocolAdapter.GatewayFrame frame, INativeGameStore? actor, NativeQuestWireReplyV404 reply)
	{
		if (_receipt != null && Volatile.Read(in _taken) == 0 && reply.ItemEventId > 0 && frame.ApiId == 143 && !(frame.ApiName != "ApiQuestGetRewardReq") && frame.PayloadFullyKnown && !frame.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> fields = frame.Fields;
			if (fields != null && fields.Count == 1 && fields.GetValueOrDefault("Id") is int id && id == 6852 && actor is PostgresNativeGameStore && !(actor.AppUid != "2") && actor.PlayerId == 1000002)
			{
				if (!(client.Client.LocalEndPoint is IPEndPoint local) || !IPAddress.IsLoopback(local.Address) || !(client.Client.RemoteEndPoint is IPEndPoint remote) || !IPAddress.IsLoopback(remote.Address))
				{
					throw new InvalidDataException("Fault must target the authenticated owned loopback socket");
				}
				if (Interlocked.CompareExchange(ref _taken, 1, 0) != 0)
				{
					return false;
				}
				using NpgsqlConnection db = new NpgsqlConnection(Environment.GetEnvironmentVariable("ROK_NATIVE_POSTGRES_CONNECTION") ?? throw new InvalidDataException("Local SQL connection required"));
				db.Open();
				using NpgsqlTransaction tx = db.BeginTransaction(IsolationLevel.RepeatableRead);
				using (NpgsqlCommand ro = new NpgsqlCommand("SET TRANSACTION READ ONLY", db, tx))
				{
					ro.ExecuteNonQuery();
				}
				using NpgsqlCommand cmd = new NpgsqlCommand("SELECT c.account_id,c.journal::text,c.journal_sha256,c.committed_ms,\n       o.id,o.payload::text,o.payload_sha256,o.created_ms\nFROM native_quest_claim_ledger_v512_claims c\nJOIN native_quest_claim_ledger_v512_outbox o USING(character_id,quest_schema,quest_id)\nJOIN characters ch ON ch.id=c.character_id AND ch.account_id=c.account_id\nWHERE c.account_id=2 AND c.character_id=2 AND c.quest_schema=0 AND c.quest_id=6852", db, tx);
				using NpgsqlDataReader row = cmd.ExecuteReader();
				if (!row.Read())
				{
					throw new InvalidDataException("Cut requires already committed owned claim and outbox");
				}
				JsonElement journal = JsonSerializer.Deserialize<JsonElement>(row.GetString(1));
				JsonElement payload = JsonSerializer.Deserialize<JsonElement>(row.GetString(5));
				string journalHash = row.GetString(2);
				long committedMs = row.GetInt64(3);
				long outboxId = row.GetInt64(4);
				string payloadHash = row.GetString(6);
				long createdMs = row.GetInt64(7);
				if (row.GetInt64(0) != 2 || Hash(journal) != journalHash || Hash(payload) != payloadHash || journal.GetProperty("domain").GetString() != "items" || journal.GetProperty("account").GetInt64() != 2 || journal.GetProperty("character").GetInt64() != 2 || journal.GetProperty("id").GetInt32() != 6852 || journal.GetProperty("committedMs").GetInt64() != committedMs || createdMs != committedMs || payload.GetProperty("journalSha256").GetString() != journalHash || row.Read())
				{
					throw new InvalidDataException("Committed claim/outbox identity and full hashes must agree");
				}
				row.Close();
				tx.Commit();
				long at = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
				if (at < committedMs)
				{
					throw new InvalidDataException("Cut precedes commit");
				}
				var evidence = new
				{
					recorded = true,
					testFaultOnly = true,
					account = 2,
					character = 2,
					quest = 6852,
					api = 143,
					itemEventId = reply.ItemEventId,
					commonOutboxId = outboxId,
					journalSha256 = journalHash,
					payloadSha256 = payloadHash,
					committedMs = committedMs,
					cutRequestedMs = at,
					replySha256 = Convert.ToHexString(SHA256.HashData(reply.Bytes)).ToLowerInvariant(),
					withheldQuestReplyBeforeWrite = true,
					sqlReadOnly = true,
					authenticatedLoopback = true,
					applicationDeliveryAckAccepted = false,
					nativeRecoveryAccepted = false
				};
				byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(evidence);
				using (FileStream file = new FileStream(_receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
				{
					file.Write(bytes);
					file.Flush(flushToDisk: true);
				}
				client.Dispose();
				return true;
			}
		}
		return false;
	}
}
