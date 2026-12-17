// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Rok.CityUpgradeV286;
using Rok.CityUpgradeV294;
using Rok.ConstructionV231;
using Rok.HospitalUpgradeV264;
using Rok.ResourceBuildingsV346;

namespace Rok.ResourceBuildingsV347;

public sealed class ResourceBuildingWire
{
	private readonly VersionedProtocolAdapter _protocol;
	private readonly ResourceBuildingStore _resources;
	private readonly CityUpgradeWire _city;

	public ResourceBuildingWire(VersionedProtocolAdapter protocol, ConstructionStore construction, HospitalUpgradeStore hospitals, CityUpgradeStore cities, ResourceBuildingStore resources)
	{
		_protocol = protocol;
		_resources = resources;
		_city = new CityUpgradeWire(_protocol, construction, hospitals, cities);
	}

	private static (long Account, long Character) Owner(INativeGameStore? actor)
	{
		if (!(actor is PostgresNativeGameStore) || !long.TryParse(actor.AppUid, out var account) || account <= 0 || actor.PlayerId <= 1000000)
		{
			throw new UnauthorizedAccessException("Authenticated resource building actor required");
		}
		return (Account: account, Character: checked(actor.PlayerId - 1000000));
	}

	private byte[] Ack(int api, int code)
	{
		return _protocol.Frame("ApiCommAck", new Dictionary<string, object>
		{
			["Api"] = api,
			["Code"] = code
		});
	}

	public bool Handles(string? api)
	{
		return _city.Handles(api);
	}

	public ConstructionDelivery Snapshot(INativeGameStore? actor, long after = 0L, bool all = false)
	{
		return _city.Snapshot(actor, after, all);
	}

	public byte[] Sync(ConstructionDelivery snapshot)
	{
		return _city.Sync(snapshot);
	}

	public HospitalUpgradeDelivery UpgradeSnapshot(INativeGameStore? actor, long after = 0L, bool all = false)
	{
		return _city.UpgradeSnapshot(actor, after, all);
	}

	public byte[] UpgradeSync(HospitalUpgradeDelivery snapshot)
	{
		return _city.UpgradeSync(snapshot);
	}

	public CityUpgradeDelivery CitySnapshot(INativeGameStore? actor, long after = 0L, bool all = false)
	{
		return _city.CitySnapshot(actor, after, all);
	}

	public byte[] CitySync(CityUpgradeDelivery snapshot)
	{
		return _city.CitySync(snapshot);
	}

	public ResourceBuildingDelivery ResourceSnapshot(INativeGameStore? actor, long after = 0L, bool all = false)
	{
		(long, long) owner = Owner(actor);
		return _resources.Delivery(owner.Item1, owner.Item2, after, all);
	}

	public Dictionary<string, object?> Info(ResourceBuildingJob j)
	{
		return new Dictionary<string, object>
		{
			["Id"] = j.Building,
			["Type"] = j.Type,
			["Pos"] = new Dictionary<string, object>
			{
				["X"] = j.X,
				["Y"] = j.Y
			},
			["Level"] = 1,
			["State"] = ((!(j.State == "building")) ? 1 : 3),
			["EndTime"] = ((j.State == "building") ? j.Due : 0),
			["CostTime"] = j.Duration
		};
	}

	public byte[] ResourceSync(ResourceBuildingDelivery snapshot)
	{
		return snapshot.Jobs.Select((ResourceBuildingJob j) => _protocol.Frame("ApiCompleteBuildingProgNtf", Info(j))).SelectMany((byte[] x) => x).ToArray();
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
					if ((uint)(type - 2) > 1u)
					{
						return _city.Reply(request, actor, out cursor);
					}
					ResourceBuildingStore resourceBuildingStore = _resources;
					long item = owner.Item1;
					long item2 = owner.Item2;
					object valueOrDefault = f.GetValueOrDefault("Discount");
					ResourceBuildingResult result = resourceBuildingStore.Begin(item, item2, type, x, y, instant, valueOrDefault is bool && (bool)valueOrDefault);
					if (!result.Success || (object)result.Job == null)
					{
						return Ack(request.ApiId, 8);
					}
					Dictionary<string, object> balance = ((PostgresNativeGameStore)actor).BuildingResources(owner.Item2.ToString(CultureInfo.InvariantCulture));
					return _protocol.Frame("ApiNewBuildingAck", Info(result.Job)).Concat(_protocol.Frame("ApiResourceNtf", balance)).ToArray();
				}
				if (request.ApiName == "ApiCompleteBuildingProgReq")
				{
					object valueOrDefault = f.GetValueOrDefault("Id");
					string id = valueOrDefault as string;
					if (id == null)
					{
						return Ack(request.ApiId, 4);
					}
					ResourceBuildingJob job = ResourceSnapshot(actor, 0L, all: true).Jobs.SingleOrDefault((ResourceBuildingJob j) => j.Building == id);
					if ((object)job != null)
					{
                        if(_city.CitySnapshot(actor,0L,all:true).Jobs.Any(j=>j.Building==id))
                            return _city.Reply(request,actor,out cursor);
						return Ack(request.ApiId, (job.State == "completed") ? 1 : 8);
					}
				}
				return _city.Reply(request, actor, out cursor);
			}
		}
		return Ack(request.ApiId, 4);
	}

	public byte[] PrepareBootstrap(byte[] bytes, INativeGameStore? actor)
	{
		byte[] prepared = bytes;
		if (!(actor is PostgresNativeGameStore pg))
		{
			return _city.PrepareBootstrap(prepared, actor);
		}
		using MemoryStream output = new MemoryStream();
		int at = 0;
		ResourceBuildingDelivery snapshot = null;
        CityUpgradeDelivery upgrades = null;
		int consumed;
		for (; at < prepared.Length; at += consumed)
		{
			if (!_protocol.TryDecodeFrame(prepared.AsSpan(at), out VersionedProtocolAdapter.GatewayFrame frame, out consumed) || (object)frame == null || consumed <= 0)
			{
				throw new InvalidDataException("Incomplete resource bootstrap stream");
			}
			Span<byte> original = prepared.AsSpan(at, consumed);
			byte[] result = original.ToArray();
			string apiName = frame.ApiName;
			if ((apiName == "ApiBuildingListNtf" || apiName == "ApiGetBuildingListAck") ? true : false)
			{
				Dictionary<string, object> fields = frame.Fields?.ToDictionary((KeyValuePair<string, object> p) => p.Key, (KeyValuePair<string, object> p) => p.Value) ?? throw new InvalidDataException("Resource list fields absent");
				if (!_protocol.Frame(frame.ApiName, fields).AsSpan().SequenceEqual(original))
				{
					throw new InvalidDataException("Resource list cannot roundtrip");
				}
				if (!(fields.GetValueOrDefault("List") is IEnumerable list))
				{
					throw new InvalidDataException("Resource building list absent");
				}
				List<object> entries = list.Cast<object>().ToList();
				if ((object)snapshot == null)
				{
					snapshot = ResourceSnapshot(actor, 0L, all: true);
				}
				ResourceBuildingJob[] jobs = snapshot.Jobs;
				foreach (ResourceBuildingJob job in jobs)
				{
					(Dictionary<string, object>, int)[] found = (from e in entries.Select((object e, int i) => (Entry: e as Dictionary<string, object>, Index: i))
						where e.Entry?.GetValueOrDefault("Id") as string == job.Building
						select e).ToArray();
					if (found.Length == 0 && !pg.DurableBuildingsEnabled)
					{
						entries.Add(Info(job));
						continue;
					}
					if (found.Length != 1)
					{
						throw new InvalidDataException("Exactly one persisted resource building required");
					}
					Dictionary<string, object> entry = found[0].Item1;
					if (!(entry.GetValueOrDefault("Type") is int type) || type != job.Type || !(entry.GetValueOrDefault("Pos") is Dictionary<string, object> pos) || !(pos.GetValueOrDefault("X") is int x) || x != job.X || !(pos.GetValueOrDefault("Y") is int y) || y != job.Y)
					{
						throw new InvalidDataException("Resource identity differs from captured task");
					}
                    // Project owned constructions before upgrades: retained
                    // native lists may not yet contain a newly built identity.
                    upgrades ??= _city.CitySnapshot(actor,0L,all:true);
                    var latest=upgrades.Jobs.LastOrDefault(j=>j.Building==job.Building);
                    if(latest is not null)
                    {
                        if(job.State!="completed" || latest.Type!=job.Type || latest.X!=job.X || latest.Y!=job.Y ||
                           Rok.CityUpgradeV286.CityUpgradeStore.BegunAt(latest)<job.Due) // local-seckill-v1: instant start lies in the past
                            throw new InvalidDataException("Resource construction/upgrade identity differs");
                    }
					entries[found[0].Item2] = Info(job);
				}
				fields["List"] = entries.ToArray();
				result = _protocol.Frame(frame.ApiName, fields);
			}
			output.Write(result);
		}
		return _city.PrepareBootstrap(output.ToArray(), actor);
	}
}
