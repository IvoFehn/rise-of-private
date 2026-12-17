namespace Rok.CityUpgradeV286;

// Strict completion only for NEW ordinary Stable/Archery 1->2 admissions.
// Do not reinterpret legacy NULL rows for unrelated historical features/jobs.
internal static class NativeMilitaryPrerequisitePolicy
{
    internal static bool Applies(int type,int toLevel)=>type is 10 or 11 && toLevel==2;
    internal static bool Completed(long schema,int level,int? state,long? deadline,long requiredLevel)
        =>schema==0 && requiredLevel>=1 && level>=requiredLevel && state==1 && deadline is null;
}
