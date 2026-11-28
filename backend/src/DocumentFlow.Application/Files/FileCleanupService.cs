using DocumentFlow.Application.Abstractions;
using DocumentFlow.Domain.Files;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace DocumentFlow.Application.Files;

public sealed record FileCleanupResult(int Deleted, int Failed);

/// <summary>
/// Deletes stored files queued in <see cref="PendingFileDeletion"/>. Safe to repeat and to run on
/// several instances at once: deleting a file that is already gone succeeds, and a queue entry is
/// removed only after its file has been deleted. If the process stops between the two steps, the
/// next run simply finds no file and removes the entry.
/// </summary>
public sealed class FileCleanupService(
    IAppDbContext db,
    IFileStorage storage,
    TimeProvider clock,
    ILogger<FileCleanupService> logger)
{
    public const int BatchSize = 50;

    /// <summary>Processes entries whose next attempt is due (used by the background worker).</summary>
    public async Task<FileCleanupResult> RunDueAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var due = await db.PendingFileDeletions
            .Where(p => p.NextAttemptAt <= now)
            .OrderBy(p => p.NextAttemptAt)
            .Take(BatchSize)
            .AsNoTracking()
            .ToListAsync(ct);
        return await ProcessAsync(due, ct);
    }

    /// <summary>Processes specific entries right away, e.g. just after they were queued.</summary>
    public async Task<FileCleanupResult> RunAsync(IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var entries = await db.PendingFileDeletions.AsNoTracking().Where(p => ids.Contains(p.Id)).ToListAsync(ct);
        return await ProcessAsync(entries, ct);
    }

    private async Task<FileCleanupResult> ProcessAsync(IReadOnlyList<PendingFileDeletion> entries, CancellationToken ct)
    {
        int deleted = 0, failed = 0;
        foreach (var entry in entries)
        {
            try
            {
                await storage.DeleteAsync(entry.StorageKey, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failed++;
                logger.LogWarning(ex, "Deleting stored file {StorageKey} failed (attempt {Attempt}); it stays queued", entry.StorageKey, entry.Attempts + 1);
                entry.RecordFailure(ex.Message, clock.GetUtcNow());

                // Set-based writes touch only this row and do nothing if another worker already removed it.
                await db.PendingFileDeletions
                    .Where(p => p.Id == entry.Id)
                    .ExecuteUpdateAsync(
                        s => s.SetProperty(p => p.Attempts, entry.Attempts)
                            .SetProperty(p => p.NextAttemptAt, entry.NextAttemptAt)
                            .SetProperty(p => p.LastError, entry.LastError),
                        ct);
                continue;
            }

            await db.PendingFileDeletions.Where(p => p.Id == entry.Id).ExecuteDeleteAsync(ct);
            deleted++;
        }

        return new FileCleanupResult(deleted, failed);
    }
}
