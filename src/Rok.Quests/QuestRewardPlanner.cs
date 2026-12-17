// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Text.Json;
using Rok.Inventory;

namespace Rok.Quests;

public sealed class QuestRewardPlanner(NativeItemDocumentCodec items, QuestConditionRegistry conditions)
{
	public QuestRewardPlan Plan(QuestDefinition q, OwnedQuestState state)
	{
		if (q.Rewards.Count == 0)
		{
			throw new NotSupportedException("Original zero-reward grant policy unproved");
		}
		QuestConditionResult questConditionResult = conditions.Evaluate(q, state);
		if (!questConditionResult.Achieved)
		{
			throw new InvalidOperationException("Owned quest condition unmet");
		}
		Dictionary<int, long> dictionary = new Dictionary<int, long>(state.Resources);
		SortedDictionary<int, long> sortedDictionary = new SortedDictionary<int, long>();
		checked
		{
			int key;
			foreach (QuestReward reward in q.Rewards)
			{
				if (reward.Type == 1)
				{
					key = reward.SubType;
					if ((key < 1 || key > 5) ? true : false)
					{
						throw new NotSupportedException("Original resource delivery unsupported");
					}
					dictionary[reward.SubType] = dictionary[reward.SubType] + reward.Amount;
					continue;
				}
				if (reward.Type == 2)
				{
					JsonElement? originalItem = reward.OriginalItem;
					if (originalItem.HasValue)
					{
						JsonElement valueOrDefault = originalItem.GetValueOrDefault();
						if (valueOrDefault.GetProperty("ID").GetInt32() == reward.SubType && valueOrDefault.GetProperty("LastTime").GetInt64() == 0)
						{
							sortedDictionary[reward.SubType] = sortedDictionary.GetValueOrDefault(reward.SubType) + reward.Amount;
							continue;
						}
					}
					throw new NotSupportedException("Unproved timed-item reward");
				}
				throw new NotSupportedException("Original reward type unimplemented");
			}
			List<NativeItemDocument> list = new List<NativeItemDocument>();
			List<NativeItemDocument> list2 = new List<NativeItemDocument>();
			foreach (KeyValuePair<int, long> item in sortedDictionary)
			{
				item.Deconstruct(out key, out var value);
				int num = key;
				long num2 = value;
				state.Items.TryGetValue(num, out NativeItemDocument value2);
				if ((value2?.Expire).HasValue)
				{
					throw new NotSupportedException("Original expiring inventory merge unproved");
				}
				if ((object)value2 != null)
				{
					list.Add(value2);
				}
				list2.Add(items.ValidateInfo(JsonSerializer.Serialize(new
				{
					Id = num,
					Cnt = (value2?.Count ?? 0) + num2
				})));
			}
			return new QuestRewardPlan(q, questConditionResult, state.Resources, new ReadOnlyDictionary<int, long>(dictionary), list.AsReadOnly(), list2.AsReadOnly());
		}
	}
}
