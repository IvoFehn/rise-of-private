// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.CityUpgradeV286;

public sealed record CityUpgradeResult(bool Success, string Reason, CityUpgradeJob? Job, bool Replayed = false);
