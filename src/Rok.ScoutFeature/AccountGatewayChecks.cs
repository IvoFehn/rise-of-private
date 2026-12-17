using System.Net;
using System.Net.Sockets;
using System.Text.Json;

// Loopback gateway check for local-accounts-v1 without the original client:
// logs in one SDK token on an already running unencrypted test server (no
// SxNtf greeting), optionally checks/renames, and records ApiRenameNtf frames
// received from other sessions. Prints one JSON summary; no credentials logged.
public static class AccountGatewayChecks
{
    // --accounts-gateway-check <schema> <port> <appUid> <appToken> <listenSeconds> [newName]
    public static int Run(string[] args)
    {
        if(args.Length is not (6 or 7))throw new ArgumentException("Usage: --accounts-gateway-check <schema> <port> <appUid> <appToken> <listenSeconds> [newName]");
        var protocol=new VersionedProtocolAdapter(args[1]);
        var port=int.Parse(args[2],System.Globalization.CultureInfo.InvariantCulture);
        var listen=TimeSpan.FromSeconds(int.Parse(args[5],System.Globalization.CultureInfo.InvariantCulture));
        var summary=new Dictionary<string,object?>{["appUid"]=args[3]};
        using var client=new TcpClient();client.Connect(IPAddress.Loopback,port);
        var stream=client.GetStream();var buffer=new List<byte>();
        var received=new List<VersionedProtocolAdapter.GatewayFrame>();
        void Send(string api,Dictionary<string,object?> fields)=>stream.Write(protocol.Frame(api,fields));
        VersionedProtocolAdapter.GatewayFrame? Await(Func<VersionedProtocolAdapter.GatewayFrame,bool> match,TimeSpan timeout)
        {
            var deadline=DateTime.UtcNow+timeout;var chunk=new byte[65536];
            while(true)
            {
                while(buffer.Count>0)
                {
                    var data=buffer.ToArray();
                    if(!protocol.TryDecodeFrame(data,out var frame,out var consumed))break;
                    buffer.RemoveRange(0,consumed);received.Add(frame!);
                    if(match(frame!))return frame;
                }
                var left=deadline-DateTime.UtcNow;if(left<=TimeSpan.Zero)return null;
                stream.ReadTimeout=Math.Max(1,(int)left.TotalMilliseconds);
                int count;
                try{count=stream.Read(chunk,0,chunk.Length);}
                catch(IOException){return null;}
                if(count==0){summary["closedByServer"]=true;return null;}
                buffer.AddRange(chunk.AsSpan(0,count).ToArray());
            }
        }
        Send("ApiLoginReq",new()
        {
            ["Acc"]=new Dictionary<string,object?>{["AppUid"]=args[3],["AppId"]=LocalSdkCredentialIssuer.AppId,["AppToken"]=args[4]},
            ["Udid"]="accounts-gateway-check",["GameVersion"]=protocol.Version
        });
        var login=Await(f=>f.ApiName is "ApiLoginAck" || f.ApiName=="ApiCommAck" && f.Fields?.GetValueOrDefault("Api") is 14,TimeSpan.FromSeconds(20));
        summary["loginAck"]=login?.ApiName=="ApiLoginAck";
        if(login?.ApiName=="ApiCommAck")summary["loginRejectedCode"]=login.Fields?.GetValueOrDefault("Code");
        if(login?.ApiName=="ApiLoginAck")
        {
            summary["playerId"]=login.Fields?.GetValueOrDefault("PlayerId");
            summary["name"]=login.Fields?.GetValueOrDefault("Name");
            summary["civilization"]=login.Fields?.GetValueOrDefault("Civilization");
            if(args.Length==7)
            {
                Send("ApiPlayerCheckNameReq",new(){["Name"]=args[6]});
                summary["checkNameCode"]=Await(f=>f.ApiName=="ApiCommAck" && f.Fields?.GetValueOrDefault("Api") is 923,TimeSpan.FromSeconds(10))?.Fields?.GetValueOrDefault("Code");
                Send("ApiRenameReq",new(){["Name"]=args[6]});
                summary["renameCode"]=Await(f=>f.ApiName=="ApiCommAck" && f.Fields?.GetValueOrDefault("Api") is 901,TimeSpan.FromSeconds(10))?.Fields?.GetValueOrDefault("Code");
            }
            Await(_=>false,listen);
        }
        summary["renameNtfs"]=received.Where(f=>f.ApiName=="ApiRenameNtf")
            .Select(f=>$"{f.Fields?.GetValueOrDefault("PlayerId")}:{f.Fields?.GetValueOrDefault("Name")}").ToArray();
        summary["framesReceived"]=received.Count;
        summary["apis"]=received.Select(f=>f.ApiName??f.ApiId.ToString(System.Globalization.CultureInfo.InvariantCulture)).Distinct().ToArray();
        Console.WriteLine(JsonSerializer.Serialize(summary));
        return 0;
    }
}
