using System.Security.Cryptography;

namespace Rok.ProtocolInputs;

// Explicit host composition authority for the exact reviewed additive ledger
// pair. This authenticates history exclusion only: TrainingStore must still
// authenticate live count constraints in each new expanded Begin transaction.
public sealed class VerifiedNativeTrainingCountHistoryAdmission
{
    public const int LedgerRevision=1002;
    public const string DdlSha256="e318b5c8cb7b9fdb74602777a45d58185cc065eb39271b2c8d2f855421dc2eab";
    public const string ExpressionSha256="f4443824b27dc253bc62060858e17a6ca92f9b0eae30b6ba30d16e6add186680";

    private VerifiedNativeTrainingCountHistoryAdmission() { }

    public static VerifiedNativeTrainingCountHistoryAdmission FromCoordinatorPins(string ddlPath,string expressionPath)
    {
        var ddl=File.ReadAllBytes(ddlPath);
        var expression=File.ReadAllBytes(expressionPath);
        if(Hash(ddl)!=DdlSha256 || expression.Length!=797 || Hash(expression)!=ExpressionSha256)
            throw new InvalidDataException("Exact coordinator-reserved1002 DDL and PostgreSQL-rendered expression pins required.");
        return new();
    }

    public bool IsTrainingCount(long revision,string checksum)
        =>revision==LedgerRevision && checksum==DdlSha256;

    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
