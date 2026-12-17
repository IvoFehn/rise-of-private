using System.Globalization;

namespace Rok.Persistence;

// Diagnostic sink for refused building, upgrade, training and research commands.
// Stores report the original API, the request's type/position/identity and the
// refusal reason. Never account, character, player names or packet payloads.
// The host installs a logger (Information level); without a sink nothing happens.
public static class LocalRejectionLog
{
    public delegate void Sink(string api,string detail,string reason);
    private static Sink? _sink;
    public static void Configure(Sink? sink)=>Volatile.Write(ref _sink,sink);

    public static void Report(string api,string reason,int? type=null,int? x=null,int? y=null,string? building=null,string? extra=null)
    {
        if(Volatile.Read(ref _sink) is not { } sink)return;
        var parts=new List<string>();
        if(type is { } t)parts.Add("type="+t.ToString(CultureInfo.InvariantCulture));
        if(x is { } px && y is { } py)parts.Add($"pos=({px.ToString(CultureInfo.InvariantCulture)},{py.ToString(CultureInfo.InvariantCulture)})");
        if(!string.IsNullOrEmpty(building))parts.Add("building="+building);
        if(!string.IsNullOrEmpty(extra))parts.Add(extra);
        try{sink(api,string.Join(" ",parts),reason);}
        catch(Exception){} // diagnostics never change a command result
    }
}
