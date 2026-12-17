// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System;
using System.Linq;
using System.Text.Json;

namespace Rok.Quests;

public sealed class HeroLevelQuestCondition : IQuestCondition
{
	public int ConditionType => 17;

	public QuestConditionResult Evaluate(QuestDefinition q, OwnedQuestState s)
	{
		if (q.Schema != 0 || q.ConditionType != 17 || q.Param1 != 0 || q.Param2 != 0 || q.Require < 1)
		{
			throw new NotSupportedException("Unproved commander quest variant");
		}
		OwnedQuestHero[] source = (from h in s.Heroes
			orderby h.Document.Level descending, h.Document.HeroId
			select h).ToArray();
		int num = source.FirstOrDefault()?.Document.Level ?? 0;
		var value = from h in source.Take(1)
			select new
			{
				heroId = h.Document.HeroId,
				revision = h.Revision,
				operationKey = h.OperationKey,
				schema = h.Document.RealmSchema,
				document = JsonSerializer.Deserialize<JsonElement>(h.Document.Json),
				sha256 = h.Document.Sha256,
				schemaSha256 = h.Document.SchemaSha256,
				catalogSha256 = h.Document.CatalogSha256
			};
		return new QuestConditionResult(q.Schema, q.Id, 17, num, num >= q.Require, JsonSerializer.SerializeToElement(value));
	}
}
