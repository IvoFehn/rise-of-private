using System.Text.Json;
using Rok.Persistence;

namespace Rok.Progression;

// Load one file once. The existing durable-job projection retains its exact
// historical serializer; XP operations retain the complete global snapshot.
// Their distinct checksums are explicit and are never substituted for each other.
public sealed class NativeProgressionRules
{
    public NativeBasisRules Basis {get;}
    public NativeHeroXpRules Experience {get;}
    public string Revision=>Experience.Revision;
    public string GlobalSha256=>Experience.Sha256;
    public string BasisSha256=>Basis.Sha256;
    public string ConfigurationPath {get;}
    public NativeProgressionRules(string configurationPath,string originalXpCatalog)
    {
        ConfigurationPath=Path.GetFullPath(configurationPath);
        var raw=File.ReadAllText(ConfigurationPath);
        Experience=NativeHeroXpRules.Restore(raw,originalXpCatalog);
        Basis=JsonSerializer.Deserialize<NativeBasisRules>(Experience.Json,NativeBasisRules.JsonOptions)
            ??throw new InvalidDataException("Unified progression basis absent");
        Basis.RequireAcceptedClientDisplay();
        if(Basis.Revision!=Experience.Revision || Basis.ClientBuild!="1.1.12.20")
            throw new InvalidDataException("Unified global rule revision/build differs");
    }
}
