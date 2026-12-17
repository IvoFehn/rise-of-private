// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.ResourceBuildingsV346;

public sealed record ResourceBuildingJob(long Id, long Account, long Character, string Building, int Type, int X, int Y, long Start, long Due, long Duration, string State, string Revision, string Terms, string TermsSha256);
