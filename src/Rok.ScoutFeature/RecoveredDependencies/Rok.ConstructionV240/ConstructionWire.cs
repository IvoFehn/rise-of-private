// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Rok.ConstructionV231;

namespace Rok.ConstructionV240;

public sealed class ConstructionWire(VersionedProtocolAdapter protocol, ConstructionStore store)
{
	private static (long Account, long Character) Owner(INativeGameStore? actor)
	{
		if (!(actor is PostgresNativeGameStore) || !long.TryParse(actor.AppUid, out var account) || account <= 0 || actor.PlayerId <= 1000000)
		{
			throw new UnauthorizedAccessException("Authenticated native construction actor required");
		}
		return (Account: account, Character: checked(actor.PlayerId - 1000000));
	}

	public bool Handles(string api)
	{
		switch (api)
		{
		case "ApiNewBuildingReq":
		case "ApiUpgradeBuildingReq":
		case "ApiRemoveBuildingReq":
		case "ApiCancelBuildingProgReq":
		case "ApiCompleteBuildingProgReq":
		case "ApiSeckillBuildingReq":
		case "ApiMoveBuildingReq":
		case "ApiRemoveBuildingsReq":
		case "ApiMoveBuildingListReq":
			return true;
		default:
			return false;
		}
	}

	private byte[] Ack(int api, int code)
	{
		return protocol.Frame("ApiCommAck", new Dictionary<string, object>
		{
			["Api"] = api,
			["Code"] = code
		});
	}

	public Dictionary<string, object?> Info(ConstructionJob job)
	{
		return new Dictionary<string, object>
		{
			["Id"] = job.Building,
			["Type"] = job.Type,
			["Pos"] = new Dictionary<string, object>
			{
				["X"] = job.X,
				["Y"] = job.Y
			},
			["Level"] = 1,
			["State"] = ((!(job.State == "building")) ? 1 : 3),
			["EndTime"] = ((job.State == "building") ? job.Due : 0),
			["CostTime"] = job.Duration
		};
	}

	public ConstructionDelivery Snapshot(INativeGameStore? actor, long after = 0L, bool all = false)
	{
		(long, long) owner = Owner(actor);
		return store.Delivery(owner.Item1, owner.Item2, after, all);
	}

	public byte[] Sync(ConstructionDelivery snapshot)
	{
		return snapshot.Jobs.Select((ConstructionJob j) => protocol.Frame("ApiCompleteBuildingProgNtf", Info(j))).SelectMany((byte[] x) => x).ToArray();
	}

	public byte[] Reply(VersionedProtocolAdapter.GatewayFrame request, INativeGameStore? actor, out long? cursor)
	{
		cursor = null;
		(long, long) owner = Owner(actor);
		if (request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> f = request.Fields;
			if (f != null)
			{
				if (request.ApiName == "ApiNewBuildingReq")
				{
					if (!(f.GetValueOrDefault("Type") is int type) || !(f.GetValueOrDefault("Pos") is Dictionary<string, object> pos) || !(pos.GetValueOrDefault("X") is int x) || !(pos.GetValueOrDefault("Y") is int y) || !(f.GetValueOrDefault("Seckill") is bool instant) || (f.TryGetValue("Discount", out var raw) && !(raw is bool)))
					{
						return Ack(request.ApiId, 4);
					}
					ConstructionStore constructionStore = store;
					long item = owner.Item1;
					long item2 = owner.Item2;
					object valueOrDefault = f.GetValueOrDefault("Discount");
					ConstructionResult result = constructionStore.Begin(item, item2, type, x, y, instant, valueOrDefault is bool && (bool)valueOrDefault);
					if (!result.Success || (object)result.Job == null)
					{
						return Ack(request.ApiId, 8);
					}
					Dictionary<string, object> resources = LocalLostLandResources.WithBalances(((PostgresNativeGameStore)actor).BuildingResources(owner.Item2.ToString(CultureInfo.InvariantCulture)), owner.Item2);
					return protocol.Frame("ApiNewBuildingAck", Info(result.Job)).Concat(protocol.Frame("ApiResourceNtf", resources)).ToArray();
				}
				if (request.ApiName == "ApiCompleteBuildingProgReq")
				{
					object valueOrDefault = f.GetValueOrDefault("Id");
					string id = valueOrDefault as string;
					if (id == null)
					{
						return Ack(request.ApiId, 4);
					}
					ConstructionJob state = store.Delivery(owner.Item1, owner.Item2, 0L, all: true).Jobs.SingleOrDefault((ConstructionJob j) => j.Building == id);
					return Ack(request.ApiId, (state?.State == "completed") ? 1 : 8);
				}
				return Ack(request.ApiId, 8);
			}
		}
		return Ack(request.ApiId, 4);
	}

	public byte[] PrepareBootstrap(byte[] bytes, INativeGameStore? actor)
	{
		if (!(actor is PostgresNativeGameStore))
		{
			return bytes;
		}
		using MemoryStream output = new MemoryStream();
		int offset = 0;
		ConstructionDelivery snapshot = null;
		int consumed;
		for (; offset < bytes.Length; offset += consumed)
		{
			if (!protocol.TryDecodeFrame(bytes.AsSpan(offset), out VersionedProtocolAdapter.GatewayFrame f, out consumed) || (object)f == null || consumed <= 0)
			{
				throw new InvalidDataException("Incomplete construction response stream");
			}
			Span<byte> original = bytes.AsSpan(offset, consumed);
			byte[] result = original.ToArray();
			string apiName = f.ApiName;
			if ((apiName == "ApiBuildingListNtf" || apiName == "ApiGetBuildingListAck") ? true : false)
			{
				Dictionary<string, object> fields = f.Fields?.ToDictionary((KeyValuePair<string, object> keyValuePair) => keyValuePair.Key, (KeyValuePair<string, object> keyValuePair) => keyValuePair.Value) ?? throw new InvalidDataException("Building list fields absent");
				if (!protocol.Frame(f.ApiName, fields).AsSpan().SequenceEqual(original))
				{
					throw new InvalidDataException("Original building list does not roundtrip");
				}
				if (!(fields.GetValueOrDefault("List") is IEnumerable list))
				{
					throw new InvalidDataException("Original building list absent");
				}
				List<object> entries = list.Cast<object>().ToList();
				if ((object)snapshot == null)
				{
					snapshot = Snapshot(actor, 0L, all: true);
				}
				ConstructionJob[] jobs = snapshot.Jobs;
				foreach (ConstructionJob j in jobs)
				{
					(Dictionary<string, object>, int)[] matches = (from e in entries.Select((object e, int i) => (Entry: e as Dictionary<string, object>, Index: i))
						where e.Entry?.GetValueOrDefault("Id") as string == j.Building
						select e).ToArray();
					if (matches.Length == 0 && actor is PostgresNativeGameStore { DurableBuildingsEnabled: false })
					{
						entries.Add(Info(j));
						continue;
					}
					if (matches.Length != 1)
					{
						throw new InvalidDataException("Exactly one persisted construction identity required");
					}
					Dictionary<string, object> existing = matches[0].Item1;
					if (!(existing.GetValueOrDefault("Type") is int type) || type != j.Type || !(existing.GetValueOrDefault("Pos") is Dictionary<string, object> pos) || !(pos.GetValueOrDefault("X") is int x) || x != j.X || !(pos.GetValueOrDefault("Y") is int y) || y != j.Y)
					{
						throw new InvalidDataException("Persisted construction identity differs from captured task");
					}
					entries[matches[0].Item2] = Info(j);
				}
				fields["List"] = entries.ToArray();
				result = protocol.Frame(f.ApiName, fields);
			}
			output.Write(result);
		}
		return output.ToArray();
	}
}
