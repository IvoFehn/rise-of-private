using System.Collections.ObjectModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Rok.Persistence;

// A representation repair for this original normal-mode build, not talent allocation.
public static class NativeHeroTalentPageCompletion
{
    public const string Policy="native-talent-page-completion-v1";
    public const string OriginalArchiveSha256="4a7d32169fdc513a3930a8afbf32e917c172504aedc1981087bdf9e045e0edff";
    public const string OriginalInitPagesSha256="3209a2ee9bf3a8515cb27236c22e77c51599c3a4fd281e26e8c7eb19ea90e36b";
    public static NativeHeroTalentPagePlan Plan(NativeHeroDocumentCodec codec,NativeHeroDocument document)
    {
        var validated=codec.Validate(document.Json,document.RealmSchema);
        if(validated!=document)throw new InvalidDataException("Original hero document metadata differs");
        if(document.RealmSchema!=0)throw new NotSupportedException("Three-page completion is established only for original normal schema0");
        var value=JsonNode.Parse(document.Json)!.AsObject();var pages=value["Pages"]!.AsArray();
        var indices=pages.Select(p=>p!["PageIdx"]!.GetValue<int>()).ToHashSet();
        if(indices.Any(i=>i is <0 or >2))throw new NotSupportedException("Unknown original normal-mode page index");
        var missing=Enumerable.Range(0,3).Where(i=>!indices.Contains(i)).ToArray();
        if(missing.Length==0)return new(document,document,Array.AsReadOnly(missing));
        foreach(var index in missing)
            // Original BuildTalentPage resolves empty names with its localized
            // LC_HERO_TALENT_PAGE_DEFAULT .. (PageIdx+1) lookup.
            pages.Add(new JsonObject{{"PageIdx",index},{"PageName",""},{"Talents",new JsonArray()}});
        return new(document,codec.Validate(value.ToJsonString(),document.RealmSchema),Array.AsReadOnly(missing));
    }
    public static string Fingerprint(NativeHeroDocument before,long expectedRevision)
    {
        if(expectedRevision<1)throw new ArgumentOutOfRangeException(nameof(expectedRevision));
        var input=string.Join(':',Policy,OriginalArchiveSha256,OriginalInitPagesSha256,before.HeroId.ToString(CultureInfo.InvariantCulture),before.RealmSchema.ToString(CultureInfo.InvariantCulture),expectedRevision.ToString(CultureInfo.InvariantCulture),before.Sha256);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();
    }
}
public sealed record NativeHeroTalentPagePlan(NativeHeroDocument Before,NativeHeroDocument After,ReadOnlyCollection<int> AddedIndices)
{
    public bool Changed=>AddedIndices.Count!=0;
}
