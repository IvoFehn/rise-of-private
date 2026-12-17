using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Rok.LocalControlV79;

// Offline check of the owned control pipe (stop, test switch drop-gateway) without
// fixed ports, client, database or the hosted server: own pipe name, own audit file
// under <root>/local/single-session, real loopback connections on ephemeral ports.
public static class ServerControlComponentChecks
{
    private sealed class Lifetime:IHostApplicationLifetime
    {
        private readonly CancellationTokenSource _started=new(),_stopping=new(),_stopped=new();
        public CancellationToken ApplicationStarted=>_started.Token;
        public CancellationToken ApplicationStopping=>_stopping.Token;
        public CancellationToken ApplicationStopped=>_stopped.Token;
        public int StopRequests;
        public void StopApplication()=>Interlocked.Increment(ref StopRequests);
    }

    private static string Send(string pipeName,string command)
    {
        using var pipe=new NamedPipeClientStream(".",pipeName,PipeDirection.InOut);
        pipe.Connect(5000);
        var bytes=Encoding.ASCII.GetBytes(command);
        pipe.Write(bytes,0,bytes.Length);pipe.Flush();
        var reply=new byte[32];
        var read=pipe.Read(reply,0,reply.Length);
        try{pipe.WriteByte(6);pipe.Flush();}catch(IOException){}
        return Encoding.ASCII.GetString(reply,0,read);
    }

    public static void Run(string root)
    {
        root=Path.GetFullPath(root);
        var runtime=Path.Combine(root,"local","single-session");
        Directory.CreateDirectory(runtime);
        var id=Guid.NewGuid().ToString("N");
        var pipeName="rok-native-control-"+id;
        var audit=Path.Combine(runtime,"server-control-check-"+id+".jsonl");
        Environment.SetEnvironmentVariable("ROK_LANDING_ROOT",root);
        Environment.SetEnvironmentVariable("ROK_NATIVE_CONTROL_PIPE",pipeName);
        Environment.SetEnvironmentVariable("ROK_NATIVE_CONTROL_AUDIT",audit);
        Environment.SetEnvironmentVariable(LocalGatewayTestDrop.Switch,null);
        var results=new List<object>();var failures=new List<string>();
        void Check(string name,bool passed,object? detail=null)
        {
            Console.WriteLine((passed?"PASS ":"FAIL ")+name+(detail is null?"":" "+JsonSerializer.Serialize(detail)));
            results.Add(new{check=name,passed,detail});
            if(!passed)failures.Add(name);
        }
        foreach(var failure in LocalGatewayTestDrop.CheckAbort())Check("abort helper: "+failure,false);
        Check("abort helper resets loopback peers",failures.Count==0);

        var lifetime=new Lifetime();
        var control=new OwnedGracefulControl(lifetime,NullLogger<OwnedGracefulControl>.Instance);
        control.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
        var peers=new List<TcpClient>();
        try
        {
            var reply=Send(pipeName,"drop-gateway\n");
            Check("drop-gateway rejected without the test switch",reply=="rejected\n",reply);
            Environment.SetEnvironmentVariable(LocalGatewayTestDrop.Switch,"1");
            reply=Send(pipeName,"drop-gateway\n");
            Check("drop-gateway without registered gateway answers no-gateway",reply=="no-gateway\n",reply);

            var port=((IPEndPoint)listener.LocalEndpoint).Port;
            var accepted=new List<TcpClient>();
            for(var i=0;i<2;i++){var peer=new TcpClient();peer.Connect(IPAddress.Loopback,port);peers.Add(peer);accepted.Add(listener.AcceptTcpClient());_=accepted[^1].GetStream();}
            using(LocalGatewayTestDrop.Register(()=>LocalGatewayTestDrop.Abort(accepted)))
            {
                var duplicate=false;
                try{using var second=LocalGatewayTestDrop.Register(()=>0);}catch(InvalidOperationException){duplicate=true;}
                Check("second gateway registration refused",duplicate);
                reply=Send(pipeName,"drop-gateway\n");
                Check("drop-gateway aborts the registered connections",reply=="dropped 2\n",reply);
                var reset=0;
                foreach(var peer in peers)
                {
                    peer.ReceiveTimeout=3000;
                    try{peer.GetStream().Read(new byte[8]);}
                    catch(IOException error) when(error.InnerException is SocketException {SocketErrorCode:SocketError.ConnectionReset}){reset++;}
                    catch(IOException){}
                }
                Check("client side sees a connection reset",reset==2,reset);
                reply=Send(pipeName,"drop-gateway\n");
                Check("second drop finds no open connection",reply=="dropped 0\n",reply);
            }
            reply=Send(pipeName,"drop-gateway\n");
            Check("handler removed with its registration",reply=="no-gateway\n",reply);
            reply=Send(pipeName,"restart\n");
            Check("unknown command rejected",reply=="rejected\n",reply);
            Check("no stop requested so far",Volatile.Read(ref lifetime.StopRequests)==0);
            reply=Send(pipeName,"stop\n");
            Check("stop still answers stopping",reply=="stopping\n",reply);
            var clock=System.Diagnostics.Stopwatch.StartNew();
            while(Volatile.Read(ref lifetime.StopRequests)==0 && clock.ElapsedMilliseconds<3000)Thread.Sleep(20);
            Check("stop requests application shutdown",Volatile.Read(ref lifetime.StopRequests)==1);
        }
        finally
        {
            foreach(var peer in peers)peer.Dispose();
            listener.Stop();
            Environment.SetEnvironmentVariable(LocalGatewayTestDrop.Switch,null);
            control.StopAsync(CancellationToken.None).GetAwaiter().GetResult();
            control.Dispose();
        }
        var kinds=File.ReadAllLines(audit).Select(line=>JsonDocument.Parse(line).RootElement.GetProperty("kind").GetString()).ToList();
        foreach(var kind in new[]{"command_rejected","drop_gateway_unavailable","drop_gateway_accepted","stop_accepted"})
            Check("audit records "+kind,kinds.Contains(kind));
        Check("audit has exactly one accepted stop",kinds.Count(kind=>kind=="stop_accepted")==1);
        Console.WriteLine(JsonSerializer.Serialize(new{check="server-control-component",passed=failures.Count==0,audit,results,failures}));
        if(failures.Count>0)throw new InvalidOperationException("Server control component check failed: "+string.Join("; ",failures));
    }
}
