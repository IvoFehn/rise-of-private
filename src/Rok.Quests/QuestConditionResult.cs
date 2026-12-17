// Reconstructed with ilspycmd 9.1 from the retained own Rok.Quests.dll (sha256 e0934034a9b9bc30e6d3e9acd0d0c61ac61542e088f48cea081803ceb4bdda6d).
using System.Text.Json;

namespace Rok.Quests;

public sealed record QuestConditionResult(int Schema, int QuestId, int ConditionType, long CurrentParam, bool Achieved, JsonElement CapturedInputs);
