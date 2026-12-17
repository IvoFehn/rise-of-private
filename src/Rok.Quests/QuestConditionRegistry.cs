// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Collections.Generic;
using System.IO;

namespace Rok.Quests;

public sealed class QuestConditionRegistry
{
	private readonly Dictionary<int, IQuestCondition> _conditions;

	public QuestConditionRegistry(IEnumerable<IQuestCondition> conditions)
	{
		_conditions = new Dictionary<int, IQuestCondition>();
		foreach (IQuestCondition condition in conditions)
		{
			if (!_conditions.TryAdd(condition.ConditionType, condition))
			{
				throw new InvalidDataException("Conflicting condition implementation");
			}
		}
	}

	public QuestConditionResult Evaluate(QuestDefinition q, OwnedQuestState s)
	{
		if (!_conditions.TryGetValue(q.ConditionType, out IQuestCondition value))
		{
			throw new NotSupportedException("Original condition semantics unimplemented");
		}
		return value.Evaluate(q, s);
	}
}
