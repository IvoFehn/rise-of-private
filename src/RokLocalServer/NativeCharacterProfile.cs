// Identity exists before the native civilization/city initialization. It must
// not be represented by invented resources, buildings or a completed intro.
public sealed record NativeCharacterProfile(string Name,int Civilization,int KingdomId,long CreatedEpoch,bool AwaitingCivilization);
public static class NativeCivilization
{
    // Stored civilization of a PostgreSQL character. Historical local stores
    // predate stored civilizations and keep the former fixed Rome (1).
    public static int Of(INativeGameStore store)=>store is PostgresNativeGameStore postgres && postgres.Civilization is >=1 and <=15 and var civilization?civilization:1;
}
