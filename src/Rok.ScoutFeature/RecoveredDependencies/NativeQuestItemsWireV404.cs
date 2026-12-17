// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Rok.NormalQuestsV378;
using Rok.Progression;

public sealed class NativeQuestItemsWireV404(VersionedProtocolAdapter protocol, NormalQuestStore quests, NativeQuestRewardStore items)
{
	private static (long Account, long Character) Owner(INativeGameStore? actor)
	{
		if (!(actor is PostgresNativeGameStore) || !long.TryParse(actor.AppUid, out var account) || account <= 0 || actor.PlayerId <= 1000000)
		{
			throw new UnauthorizedAccessException("Authenticated quest actor required");
		}
		return (Account: account, Character: checked(actor.PlayerId - 1000000));
	}

	public bool Handles(string? api)
	{
		if (api == "ApiQuestListReq" || api == "ApiQuestGetRewardReq")
		{
			return true;
		}
		return false;
	}

	private byte[] Ack(int api, int code)
	{
		return protocol.Frame("ApiCommAck", new Dictionary<string, object>
		{
			["Api"] = api,
			["Code"] = code
		});
	}

	private static Dictionary<string, object?> Quest(NormalQuestView q)
	{
		return new Dictionary<string, object>
		{
			["Id"] = q.Id,
			["Type"] = 2,
			["Stat"] = q.Stat,
			["CurrentParam"] = q.CurrentParam
		};
	}

	private byte[] List(long account, long character)
	{
		NormalQuestSnapshot s = quests.Read(account, character);
		NativeQuestRewardResult reward = items.Read(account, character);
		IEnumerable<NormalQuestView> active = s.Normal.Concat(reward.Replayed ? ((IEnumerable<NormalQuestView>)Array.Empty<NormalQuestView>()) : ((IEnumerable<NormalQuestView>)new NormalQuestView[1]
		{
			new NormalQuestView(6852, (reward.CurrentParam < 3) ? 1 : 2, reward.CurrentParam)
		}));
		return protocol.Frame("ApiQuestListNtf", new Dictionary<string, object>
		{
			["DailyQuests"] = Array.Empty<object>(),
			["NormalQuests"] = active.Select(Quest).ToArray(),
			["CompletedQuests"] = s.Completed.Concat((!reward.Replayed) ? ((IEnumerable<int>)Array.Empty<int>()) : ((IEnumerable<int>)new int[1] { 6852 })).Order().ToArray(),
			["Chests"] = Array.Empty<object>(),
			["QuestScores"] = 0,
			["UseNext2"] = false
		});
	}

	public NativeQuestWireReplyV404 Reply(VersionedProtocolAdapter.GatewayFrame request, INativeGameStore? actor)
	{
		(long, long) owner = Owner(actor);
		if (Handles(request.ApiName) && request.PayloadFullyKnown && !request.PayloadHasDuplicateScalars)
		{
			IReadOnlyDictionary<string, object> f = request.Fields;
			if (f != null)
			{
				if (request.ApiName == "ApiQuestListReq")
				{
					return new NativeQuestWireReplyV404((f.Count == 0) ? Ack(140, 1).Concat(List(owner.Item1, owner.Item2)).ToArray() : Ack(140, 4), 0L);
				}
				if (f.Count != 1 || !(f.GetValueOrDefault("Id") is int id) || id <= 0)
				{
					return new NativeQuestWireReplyV404(Ack(143, 4), 0L);
				}
				long itemEvent = 0L;
				bool applied;
				NormalQuestView quest;
				Dictionary<int, long> balances;
				if (id == 6852)
				{
					NativeQuestRewardResult r;
					try{r=items.Claim(owner.Item1,owner.Item2,id);}
					catch(NativeRetainedHistoryUnavailableException){return new NativeQuestWireReplyV404(Ack(143,8),0L);}
					applied = r.Applied;
					quest = new NormalQuestView(6852, 3, r.CurrentParam);
					balances = r.Resources;
					if (applied)
					{
						itemEvent = (r.Items ?? throw new InvalidDataException("Applied reward lacks committed item event")).Id;
					}
				}
				else
				{
					NormalQuestClaim r2 = quests.Claim(owner.Item1, owner.Item2, id);
					applied = r2.Applied;
					quest = r2.Quest;
					balances = r2.Resources;
				}
				if (!applied)
				{
					return new NativeQuestWireReplyV404(Ack(143, 8).Concat(List(owner.Item1, owner.Item2)).ToArray(), 0L);
				}
				Dictionary<string, object> resources = new Dictionary<string, object> { ["Res"] = (from x in balances
					orderby x.Key
					select new Dictionary<string, object>
					{
						["Type"] = x.Key,
						["Value"] = x.Value
					}).ToArray() };
				Dictionary<string, object> dictionary = new Dictionary<string, object>();
				dictionary["Quests"] = new Dictionary<string, object>[1] { Quest(quest) };
				Dictionary<string, object> update = dictionary;
				return new NativeQuestWireReplyV404(protocol.Frame("ApiResourceNtf", resources).Concat(protocol.Frame("ApiQuestUpdateNtf", update)).Concat(List(owner.Item1, owner.Item2))
					.Concat(Ack(143, 1))
					.ToArray(), itemEvent);
			}
		}
		return new NativeQuestWireReplyV404(Ack(request.ApiId, 4), 0L);
	}
}
