using System.Net;
using System.Net.Sockets;

// Local test switch for the reconnect check (docs/specs/reconnect.md), not a game rule.
// With ROK_TEST_GATEWAY_DROP=1 the owned control pipe accepts "drop-gateway\n" and
// aborts (RST) every open 3101 gateway connection of this server process, so the
// original client sees a network interruption and logs in again with ReConnect=true.
// Off by default; listeners, database and process stay as they are.
public static class LocalGatewayTestDrop
{
    public const string Switch="ROK_TEST_GATEWAY_DROP";
    public static bool Enabled=>Environment.GetEnvironmentVariable(Switch)=="1";
    private static readonly object Gate=new();
    private static Func<int>? _handler;

    // Only the running gateway listener registers; null when no listener exists.
    public static IDisposable Register(Func<int> handler)
    {
        lock(Gate)
        {
            if(_handler is not null)throw new InvalidOperationException("Gateway drop handler already registered");
            _handler=handler;
        }
        return new Registration(handler);
    }

    public static int? Drop()
    {
        Func<int>? handler;
        lock(Gate)handler=_handler;
        return handler?.Invoke();
    }

    // Abortive close: Close(0) sends RST instead of FIN (no shutdown first), like a lost network path.
    public static int Abort(IEnumerable<TcpClient> clients)
    {
        var count=0;
        foreach(var client in clients)
        {
            try
            {
                if(client.Client is not { } socket)continue;
                socket.Close(0);
            }
            catch(ObjectDisposedException){continue;}
            catch(SocketException){}
            try{client.Dispose();}catch(Exception error) when(error is IOException or SocketException or ObjectDisposedException){}
            count++;
        }
        return count;
    }

    private sealed class Registration(Func<int> handler):IDisposable
    {
        public void Dispose(){lock(Gate)if(ReferenceEquals(_handler,handler))_handler=null;}
    }

    // Offline component check: abort of real loopback connections (no fixed ports).
    internal static List<string> CheckAbort()
    {
        var failures=new List<string>();
        var listener=new TcpListener(IPAddress.Loopback,0);
        listener.Start();
        try
        {
            var port=((IPEndPoint)listener.LocalEndpoint).Port;
            var peers=new List<TcpClient>();var accepted=new List<TcpClient>();
            for(var i=0;i<2;i++){var peer=new TcpClient();peer.Connect(IPAddress.Loopback,port);peers.Add(peer);accepted.Add(listener.AcceptTcpClient());_=accepted[^1].GetStream();}
            var dropped=Abort(accepted);
            if(dropped!=2)failures.Add("abort count "+dropped);
            if(Abort(accepted)!=0)failures.Add("second abort of disposed clients counted");
            foreach(var peer in peers)
            {
                peer.ReceiveTimeout=3000;
                try
                {
                    var read=peer.GetStream().Read(new byte[16]);
                    failures.Add("peer saw orderly close ("+read+" bytes) instead of reset");
                }
                catch(IOException error) when(error.InnerException is SocketException {SocketErrorCode:SocketError.ConnectionReset}){}
                catch(IOException error){failures.Add("peer read ended with "+((error.InnerException as SocketException)?.SocketErrorCode.ToString()??error.GetType().Name));}
                peer.Dispose();
            }
        }
        finally{listener.Stop();}
        return failures;
    }
}
