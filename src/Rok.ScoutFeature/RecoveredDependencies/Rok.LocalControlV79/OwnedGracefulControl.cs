// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Rok.LocalControlV79;

public sealed class OwnedGracefulControl : BackgroundService
{
	private readonly IHostApplicationLifetime _lifetime;

	private readonly ILogger<OwnedGracefulControl> _logger;

	private readonly string _pipeName;

	private readonly StreamWriter _audit;

	private readonly object _auditLock = new object();

	private readonly IDisposable _starting;

	private readonly IDisposable _stopping;

	private readonly IDisposable _stopped;

	private long _accepted;

	public OwnedGracefulControl(IHostApplicationLifetime lifetime, ILogger<OwnedGracefulControl> logger)
	{
		_lifetime = lifetime;
		_logger = logger;
		_pipeName = Environment.GetEnvironmentVariable("ROK_NATIVE_CONTROL_PIPE") ?? throw new InvalidDataException("Explicit owned control pipe required");
		if (!Regex.IsMatch(_pipeName, "\\Arok-native-control-[0-9a-f]{32}\\z"))
		{
			throw new InvalidDataException("Invalid owned control pipe name");
		}
		string root = Path.GetFullPath(Environment.GetEnvironmentVariable("ROK_LANDING_ROOT") ?? throw new InvalidDataException("Explicit workspace root required"));
		string path = Path.GetFullPath(Environment.GetEnvironmentVariable("ROK_NATIVE_CONTROL_AUDIT") ?? throw new InvalidDataException("Explicit new control receipt required"));
		string evidence = Path.Combine(root, "evidence") + Path.DirectorySeparatorChar;
		string local = Path.Combine(root, "local", "single-session") + Path.DirectorySeparatorChar;
		if (!Path.IsPathFullyQualified(path) || (!path.StartsWith(evidence, StringComparison.OrdinalIgnoreCase) && !path.StartsWith(local, StringComparison.OrdinalIgnoreCase)))
		{
			throw new InvalidDataException("Control receipt must be inside this workspace's evidence or local runtime directory");
		}
		_audit = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
		{
			AutoFlush = true
		};
		_starting = lifetime.ApplicationStarted.Register(delegate
		{
			Record("application_started");
		});
		_stopping = lifetime.ApplicationStopping.Register(delegate
		{
			Record("application_stopping");
		});
		_stopped = lifetime.ApplicationStopped.Register(delegate
		{
			Record("application_stopped");
		});
	}

	private void Record(string kind)
	{
		lock (_auditLock)
		{
			_audit.WriteLine(JsonSerializer.Serialize(new
			{
				kind = kind,
				pid = Environment.ProcessId,
				utcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
				pipeName = _pipeName,
				currentUserOnly = true,
				acceptedCommands = Interlocked.Read(in _accepted)
			}));
		}
	}

	private async Task<bool> Reply(NamedPipeServerStream pipe, byte[] response, CancellationToken ct)
	{
		await pipe.WriteAsync(response, ct);
		await pipe.FlushAsync(ct);
		byte[] ack = new byte[1];
		bool received = await pipe.ReadAsync(ack, ct) == 1 && ack[0] == 6;
		Record(received ? "reply_acknowledged" : "reply_unacknowledged");
		return received;
	}

	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try
            {
                await pipe.WaitForConnectionAsync(stoppingToken);
                using var request = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                request.CancelAfter(TimeSpan.FromSeconds(2));
                var command = new byte[16]; var count = 0;
                while (count < command.Length)
                {
                    var n = await pipe.ReadAsync(command.AsMemory(count, 1), request.Token);
                    if (n == 0) break;
                    count += n;
                    if (command[count - 1] == 10) break;
                }
                // Test switch only (ROK_TEST_GATEWAY_DROP=1, docs/specs/reconnect.md): abort the open gateway connections.
                if (LocalGatewayTestDrop.Enabled && command.AsSpan(0, count).SequenceEqual("drop-gateway\n"u8))
                {
                    var dropped = LocalGatewayTestDrop.Drop();
                    Record(dropped is null ? "drop_gateway_unavailable" : "drop_gateway_accepted");
                    _logger.LogInformation("Owned current-user control dropped {Count} gateway connections (test switch)", dropped ?? 0);
                    await Reply(pipe, Encoding.ASCII.GetBytes(dropped is null ? "no-gateway\n" : "dropped " + dropped + "\n"), request.Token);
                    continue;
                }
                if (!command.AsSpan(0, count).SequenceEqual("stop\n"u8))
                {
                    Record("command_rejected");
                    await Reply(pipe, "rejected\n"u8.ToArray(), request.Token);
                    continue;
                }
                if (!await Reply(pipe, "stopping\n"u8.ToArray(), request.Token)) continue;
                Interlocked.Increment(ref _accepted);
                Record("stop_accepted");
                _logger.LogInformation("Owned current-user control requested application shutdown");
                _lifetime.StopApplication();
                return;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { Record("command_timeout"); }
            catch (IOException) when (!stoppingToken.IsCancellationRequested) { Record("control_peer_closed"); }
        }
    }

	public override void Dispose()
	{
		_starting.Dispose();
		_stopping.Dispose();
		_stopped.Dispose();
		lock (_auditLock)
		{
			_audit.Dispose();
		}
		base.Dispose();
	}
}
