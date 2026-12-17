// Reconstructed from the retained own Hall4 progression DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System.Collections.Generic;
using Rok.Inventory;

namespace Rok.Progression;

public sealed record NativeQuestRewardResult(bool Applied, bool Replayed, long QuestEventId, NativeItemOutboxEvent? Items, int CurrentParam, Dictionary<int, long> Resources);
