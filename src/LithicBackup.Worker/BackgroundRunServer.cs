using LithicBackup.Infrastructure.FileSystem;

namespace LithicBackup.Worker;

/// <summary>
/// Tells the app what this service is backing up, for the rows of the sets: see
/// <see cref="BackgroundRunPipe"/>.
/// </summary>
internal sealed class BackgroundRunServer(BackgroundRunBoard board, ILogger<BackgroundRunServer> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Running backups shown on \\\\.\\pipe\\{Pipe}.", BackgroundRunPipe.Name);
        try
        {
            await BackgroundRunPipe.ServeAsync(board.Running, board.WaitForRunAsync, stoppingToken,
                ex => logger.LogWarning(ex, "Telling the app what is being backed up failed."));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }
}
