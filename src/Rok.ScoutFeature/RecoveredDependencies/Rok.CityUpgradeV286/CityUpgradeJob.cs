// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
namespace Rok.CityUpgradeV286;

public sealed record CityUpgradeJob(long Id, long Account, long Character, string Building, int Type, int X, int Y, int FromLevel, int ToLevel, long Start, long Due, long Duration, string State, string Revision, string Terms, string TermsSha256)
{
    public long? EffectiveDue {get;init;}
    public long Deadline=>EffectiveDue??Due;
}
