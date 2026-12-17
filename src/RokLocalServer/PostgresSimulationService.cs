using Rok.Persistence;

// Independent of connected gateway sessions or configured SDK characters.
public sealed class PostgresSimulationService(DurableTaskStore tasks,ILogger<PostgresSimulationService> logger,
    TimeProvider? clock=null):BackgroundService
{
    private readonly TimeProvider _clock=clock??TimeProvider.System;
    private long _completed;
    public long CompletedJobs=>Interlocked.Read(ref _completed);
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        while(!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var count=tasks.AdvanceDue(_clock.GetUtcNow().ToUnixTimeMilliseconds(),cancellation:stoppingToken);
                Interlocked.Add(ref _completed,count);
                if(count>0)logger.LogInformation("Durable PostgreSQL tasks completed: {Count}; results and outbox committed together",count);
            }
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
            catch(Exception error){logger.LogError(error,"Durable task transaction failed; pending state retained for retry");}
            try{if(!await timer.WaitForNextTickAsync(stoppingToken))break;}
            catch(OperationCanceledException) when(stoppingToken.IsCancellationRequested){break;}
        }
    }
}
