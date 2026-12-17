// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.ResourceBuildingsV346;

public sealed record ResourceBuildingResult(bool Success, string Reason, ResourceBuildingJob? Job, bool Replayed = false);
