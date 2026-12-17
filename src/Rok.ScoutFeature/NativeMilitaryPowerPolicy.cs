using System.Text.Json;
using System.Text.RegularExpressions;
using Rok.CityUpgradeV286;
using Rok.ConstructionV231;
using Rok.Persistence;
using Rok.ProtocolInputs;

namespace Rok.PowerV131;

// Component admission, not original-client acceptance. Current opt-in cannot
// authorize arbitrary levels; a revoked opt-in may only retain an owned job.
internal sealed class NativeMilitaryPowerPolicy
{
    private readonly CityUpgradeRules _frozen;
    private readonly HashSet<int> _current;
    internal NativeMilitaryPowerPolicy(CityUpgradeRules rules)
    {
        if(rules.Original.CatalogHash!=VerifiedNativeRuleInput.OriginalCatalogSha256)
            throw new InvalidDataException("Pinned military power catalogue required");
        var rows=new Dictionary<(int,int),Dictionary<string,JsonElement>>();
        foreach(var (type,level,hash) in new[] {
            (10,1,"792ed9bc06d701a2ecb5eddb710ef6fcc6f034189f177c956b7217bf084c12a8"),
            (10,2,"370a8dcdb423609fe042fdb8053f80bec4ef4cf593ba817f5ab67e6cb00f67a3"),
            (11,1,"acc8140cc9bcc4e4cfc395b042f3c6e752ee0d2f17e6322899866efbfcded4f4"),
            (11,2,"2744e186965382d888b9ac20ed817ff9f6bd4a967a8f0f25e360c17848924d63")})
        {
            var copy=rules.Row(type,level).ToDictionary(p=>p.Key,p=>p.Value.Clone(),StringComparer.Ordinal);
            if(ConstructionRules.TermsHash(JsonSerializer.SerializeToElement(copy))!=hash)
                throw new InvalidDataException("Whole original military power row differs");
            rows.Add((type,level),copy);
        }
        _current=rules.AdmittedRows.Where(id=>id is 1002 or 1102).ToHashSet();
        if(_current.Count!=0 && (rules.Original.ExtensionRevision!=NativeOrdinaryMilitaryUpgradeAdmission.Revision ||
            !Hash(rules.Original.ExtensionHash) || !rules.Original.Revision.EndsWith(":"+NativeOrdinaryMilitaryUpgradeAdmission.Revision,StringComparison.Ordinal)))
            throw new InvalidDataException("Validated opt-in military lineage required");
        _frozen=rules with {AdmittedRows=[],Original=rules.Original with {Buildings=rows}};
    }
    internal bool AdmitsCurrent(int type)=>type is 10 or 11 && _current.Contains(type*100+2);
    internal static bool IsTransition(NativeBuildingEffectInput b)=>b.Schema==0 && b.Type is 10 or 11 &&
        ((b.State==2 && b.Level==1) || (b.State==1 && b.Level==2));
    internal bool Allows(NativeBuildingEffectInput b,CityUpgradeJob? job,long account,long character,int x,int y,long? deadline)
    {
        if(!IsTransition(b))return false;
        if(AdmitsCurrent(b.Type))return true;
        if(job is null)return false;
        if(job.Id<=0 || job.Account!=account || job.Character!=character || job.Building!=b.Id ||
            job.Type!=b.Type || job.FromLevel!=1 || job.ToLevel!=2 || job.X!=x || job.Y!=y ||
            (b.State==2 ? job.State!="upgrading" || deadline!=job.Due : job.State!="completed" || deadline is not null))
            throw new InvalidDataException("Exact owned frozen military power identity/state required");
        CityUpgradeStore.ValidateCapturedTerms(_frozen,job);
        using var doc=JsonDocument.Parse(job.Terms);
        var terms=doc.RootElement;
        if(!job.Revision.EndsWith(":"+NativeOrdinaryMilitaryUpgradeAdmission.Revision,StringComparison.Ordinal) ||
            terms.GetProperty("extensionRevision").GetString()!=NativeOrdinaryMilitaryUpgradeAdmission.Revision ||
            !Hash(terms.GetProperty("extensionHash").GetString()))
            throw new InvalidDataException("Captured military opt-in lineage required");
        return true;
    }
    private static bool Hash(string? value)=>Regex.IsMatch(value??"","^[a-f0-9]{64}$");
}
