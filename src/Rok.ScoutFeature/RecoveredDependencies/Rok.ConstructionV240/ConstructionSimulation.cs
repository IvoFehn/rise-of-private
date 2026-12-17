// Reconstructed from the retained own Hall4 server DLL; fresh native acceptance required.
#nullable enable annotations
#nullable disable warnings
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Rok.ConstructionV231;

namespace Rok.ConstructionV240;

public sealed class ConstructionSimulation(ConstructionStore store, ILogger<ConstructionSimulation> logger) : BackgroundService()
{
	protected override async Task ExecuteAsync(CancellationToken stoppingToken)
	{
		// local-construction-retry-v1: every failed completion attempt is logged once with its stack trace
		// (the store backs off 1, 2, 4, 8 s and quarantines the job after MaxCompletionAttempts).
		Exception reported = null;
		store.CompletionFailed = (job, error, attempt, quarantined) =>
		{
			reported ??= error; // AdvanceDue rethrows the first failure of the pass
			if (quarantined)
				logger.LogError(error, "Construction job {Job} quarantined after {Attempts} failed completion attempts: {ErrorType}: {Message}. The job is no longer retried (table native_construction_v231_quarantine); its building stays under construction.", job, attempt, error.GetType().Name, error.Message);
			else
				logger.LogError(error, "Construction job {Job} completion attempt {Attempt}/{Max} failed, retried with back-off: {ErrorType}: {Message}", job, attempt, ConstructionStore.MaxCompletionAttempts, error.GetType().Name, error.Message);
		};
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
						logger.LogInformation("Durable native Hospital1 completed: {Count}", count);
					}
				}
				catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
				{
					break;
				}
				catch (Exception ex2)
				{
					// Per-job details (with stack trace) come from CompletionFailed; failures outside a job
					// (e.g. the due query) are logged here with their stack trace.
					Exception error = ex2;
					if (!ReferenceEquals(error, reported))
						logger.LogError(error, "Construction retained for retry: {ErrorType}: {Message}", error.GetType().Name, error.Message);
					reported = null;
				}
			}
			while (await timer.WaitForNextTickAsync(stoppingToken));
		}
		catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
		{
		}
	}
}
