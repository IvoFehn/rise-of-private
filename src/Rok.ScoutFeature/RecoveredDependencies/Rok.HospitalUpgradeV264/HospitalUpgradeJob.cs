// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.HospitalUpgradeV264;

public sealed record HospitalUpgradeJob(long Id, long Account, long Character, string Building, int X, int Y, int FromLevel, int ToLevel, long Start, long Due, long Duration, string State, string Revision, string Terms, string TermsSha256);
