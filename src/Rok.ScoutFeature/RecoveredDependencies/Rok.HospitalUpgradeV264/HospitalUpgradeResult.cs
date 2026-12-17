// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.HospitalUpgradeV264;

public sealed record HospitalUpgradeResult(bool Success, string Reason, HospitalUpgradeJob? Job, bool Replayed = false);
