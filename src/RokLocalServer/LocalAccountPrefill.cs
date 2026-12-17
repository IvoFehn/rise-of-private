using System.Globalization;

// Test-only form prefill for the click-only client harness (no keyboard input):
// ROK_ACCOUNTS_SDK_PREFILL="14443=Name:Passwort;14444=Name2:Passwort2".
// It only fills the visible fields; identity still comes from the issued token.
// Never commit real values; loopback test accounts only.
public sealed class LocalAccountPrefill
{
    private readonly Dictionary<int,(string Name,string Password)> _ports=new();
    public static LocalAccountPrefill Parse(string? value)
    {
        var result=new LocalAccountPrefill();
        if(string.IsNullOrWhiteSpace(value))return result;
        foreach(var entry in value.Split(';',StringSplitOptions.RemoveEmptyEntries))
        {
            var portSplit=entry.Split('=',2);var credentials=portSplit.Length==2?portSplit[1].Split(':',2):[];
            if(portSplit.Length!=2 || credentials.Length!=2 || !int.TryParse(portSplit[0],NumberStyles.None,CultureInfo.InvariantCulture,out var port) ||
               port is <1 or >65535 || credentials[0].Length is 0 or >64 || credentials[1].Length is 0 or >128 || !result._ports.TryAdd(port,(credentials[0],credentials[1])))
                throw new InvalidOperationException("ROK_ACCOUNTS_SDK_PREFILL must be port=name:password entries");
        }
        return result;
    }
    public (string Name,string Password)? For(int port)=>_ports.TryGetValue(port,out var value)?value:null;
}
