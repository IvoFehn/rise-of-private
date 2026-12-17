// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Linq;
using System.Text.Json;

namespace Rok.Quests;

public sealed class BuildingLevelQuestCondition : IQuestCondition
{
	public int ConditionType => 8;

	public QuestConditionResult Evaluate(QuestDefinition q, OwnedQuestState s)
	{
		if (q.Schema != 0 || q.ConditionType != 8 || q.Param1 <= 0 || q.Param2 < 1 || q.Require < 1)
		{
			throw new NotSupportedException("Unproved building quest variant");
		}
		OwnedQuestBuilding[] source = s.Buildings.Where((OwnedQuestBuilding b) => b.Type == q.Param1).OrderBy<OwnedQuestBuilding, string>((OwnedQuestBuilding b) => b.Id, StringComparer.Ordinal).ToArray();
		long num = source.LongCount(delegate(OwnedQuestBuilding b)
		{
			bool flag = b.CompletedLevel >= q.Param2;
			bool flag2 = flag;
			if (flag2)
			{
				int state = b.State;
				bool flag3 = (uint)(state - 1) <= 1u;
				flag2 = flag3;
			}
			return flag2;
		});
		return new QuestConditionResult(q.Schema, q.Id, 8, num, num >= q.Require, JsonSerializer.SerializeToElement(source.Select((OwnedQuestBuilding b) => b.CapturedRow)));
	}
}
