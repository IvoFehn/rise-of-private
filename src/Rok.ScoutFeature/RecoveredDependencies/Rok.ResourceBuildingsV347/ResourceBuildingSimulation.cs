// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rok.ResourceBuildingsV346;

namespace Rok.ResourceBuildingsV347;

public sealed class ResourceBuildingSimulation(ResourceBuildingStore store, ILogger<ResourceBuildingSimulation> logger) : BackgroundService()
{
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		using PeriodicTimer timer = new PeriodicTimer(TimeSpan.FromMilliseconds(100.0));
		try
		{
			do
			{
				try
				{
					int count = store.AdvanceDue(stoppingToken);
					if (count > 0)
					{
						logger.LogInformation("Durable original Farm/Mill1 completed: {Count}", count);
					}
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex2)
				{
					Exception error = ex2;
					logger.LogError("Resource building retained for retry: {ErrorType}", error.GetType().Name);
				}
			}
			while (await timer.WaitForNextTickAsync(stoppingToken));
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}
	}
}
