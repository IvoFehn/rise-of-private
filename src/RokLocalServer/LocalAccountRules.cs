using System.Globalization;
using System.Text.Json;

// Own account rules "local-accounts-v1" (docs/local-rules/accounts.md). Read from
// the optional "accounts" section of ROK_LOCAL_GAME_RULES. Without that file or
// with enabled=false the previous port-profile behaviour is unchanged.
public sealed record LocalAccountRules(
    string Revision,
    bool Enabled,
    bool LegacyPortProfiles,
    bool PersistentTokens,
    TimeSpan TokenLifetime,
    int Pbkdf2Iterations,
    int AccountNameMin,int AccountNameMax,
    int PasswordMin,int PasswordMax,
    int CharacterNameMin,int CharacterNameMax,
    bool RegisterWithoutPendingNames,
    string DefaultNamePrefix,
    bool RenameEnabled)
{
    public static readonly LocalAccountRules Disabled=new("local-accounts-v1",false,true,false,TimeSpan.FromHours(24),
        210_000,3,16,6,128,3,16,false,"Gov",false);

    public static LocalAccountRules Current { get; } = Load(Environment.GetEnvironmentVariable("ROK_LOCAL_GAME_RULES"));

    public static LocalAccountRules Load(string? path)
    {
        if(string.IsNullOrWhiteSpace(path))return Disabled;
        using var doc=JsonDocument.Parse(File.ReadAllBytes(path));
        if(!doc.RootElement.TryGetProperty("accounts",out var a))return Disabled;
        var revision=a.GetProperty("revision").GetString()??"";
        if(!revision.StartsWith("local-accounts-",StringComparison.Ordinal))throw new InvalidDataException("Account rule revision must start with local-accounts-");
        int Int(string name,int fallback,int min,int max)
        {
            var value=a.TryGetProperty(name,out var e)?e.GetInt32():fallback;
            return value>=min && value<=max?value:throw new InvalidDataException("Account rule out of range: "+name);
        }
        bool Bool(string name,bool fallback)=>a.TryGetProperty(name,out var e)?e.GetBoolean():fallback;
        var d=Disabled;
        var rules=new LocalAccountRules(revision,Bool("enabled",false),Bool("legacyPortProfiles",d.LegacyPortProfiles),
            Bool("persistentTokens",d.PersistentTokens),TimeSpan.FromHours(Int("tokenLifetimeHours",24,1,720)),
            Int("pbkdf2Iterations",d.Pbkdf2Iterations,100_000,5_000_000),
            Int("accountNameMin",d.AccountNameMin,1,64),Int("accountNameMax",d.AccountNameMax,1,64),
            Int("passwordMin",d.PasswordMin,1,256),Int("passwordMax",d.PasswordMax,1,256),
            Int("characterNameMin",d.CharacterNameMin,1,64),Int("characterNameMax",d.CharacterNameMax,1,64),
            Bool("registerWithoutPendingNames",true),
            a.TryGetProperty("defaultNamePrefix",out var prefix)?prefix.GetString()??d.DefaultNamePrefix:d.DefaultNamePrefix,
            Bool("renameEnabled",true));
        if(rules.AccountNameMin>rules.AccountNameMax || rules.PasswordMin>rules.PasswordMax || rules.CharacterNameMin>rules.CharacterNameMax ||
           !rules.ValidCharacters(rules.DefaultNamePrefix) || rules.DefaultNamePrefix.Length+8>rules.CharacterNameMax)
            throw new InvalidDataException("Inconsistent account rule limits");
        return rules;
    }

    // Letters/digits of any script plus _ - . ; no spaces or control characters.
    public bool ValidCharacters(string value)=>value.Length>0 && value.All(c=>char.IsLetterOrDigit(c) || c is '_' or '-' or '.');
    public string? AccountNameError(string? name)=>name is null || name.Length<AccountNameMin || name.Length>AccountNameMax ? "invalid-name-length" :
        !ValidCharacters(name) ? "invalid-name-format" : null;
    public string? PasswordError(string? password)=>password is null || password.Length<PasswordMin || password.Length>PasswordMax || password.Any(char.IsControl)
        ? "invalid-password" : null;
    // Original ErrorCode values: OK=1, PlayerNameLengthErr=1014, PlayerNameFormatErr=1015, PlayerNameLengthShortErr=1023.
    public int CharacterNameCode(string? name)=>name is null || name.Length==0 || name.Length<CharacterNameMin ? 1023 :
        name.Length>CharacterNameMax ? 1014 : !ValidCharacters(name) ? 1015 : 1;
    public string GeneratedName(long account,int attempt)=>DefaultNamePrefix+account.ToString(CultureInfo.InvariantCulture)+
        (attempt==0?"":"-"+attempt.ToString(CultureInfo.InvariantCulture));
}
