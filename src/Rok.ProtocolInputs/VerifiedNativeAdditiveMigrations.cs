namespace Rok.ProtocolInputs;

// Explicit composition admission. Only this exact additive migration may be
// omitted when comparing the immutable imported pre-research schema records.
// A different checksum or any other revision remains a verification failure.
public static class VerifiedNativeAdditiveMigrations
{
    public const int TechniqueRevision=1001;
    public const string TechniqueChecksum="b980444af3263c1f80ba72b3256667d654a6d315e9638a6f91e1242426edba9f";
    public static bool IsTechnique(long revision,string checksum)
        =>revision==TechniqueRevision && checksum==TechniqueChecksum;
}
