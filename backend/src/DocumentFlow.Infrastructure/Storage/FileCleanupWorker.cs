using DocumentFlow.Application.Files;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DocumentFlow.Infrastructure.Storage;

public sealed class FileCleanupOptions
{
    public const string SectionName = "FileCleanup";

    /// <summary>Runs the background retry loop. Deletions are always attempted immediately as well.</summary>
    public bool Enabled { get; set; } = true;

    public int IntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Retries queued file deletions. It runs once at start-up, which picks up work left by a crash or
/// restart, and then on a fixed interval.
/// </summary>
internal sealed class FileCleanupWorker(
    IServiceScopeFactory scopes,
    IOptions<FileCleanupOptions> options,
    ILogger<FileCleanupWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var settings = options.Value;
        if (!settings.Enabled)
        {
            return;
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(settings.IntervalSeconds, 1)));
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var result = await scope.ServiceProvider.GetRequiredService<FileCleanupService>().RunDueAsync(stoppingToken);
                if (result.Deleted + result.Failed > 0)
                {
                    logger.LogInformation("File cleanup: {Deleted} deleted, {Failed} still pending", result.Deleted, result.Failed);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "File cleanup run failed; it will be retried");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
