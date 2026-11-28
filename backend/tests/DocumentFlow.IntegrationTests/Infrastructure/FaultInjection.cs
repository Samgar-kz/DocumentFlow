using DocumentFlow.Application.Abstractions;
using DocumentFlow.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocumentFlow.IntegrationTests.Infrastructure;

/// <summary>Switches that let tests simulate infrastructure failures. Everything is off by default.</summary>
public sealed class FaultInjection
{
    private int _failingFileDeletes;

    /// <summary>The next <paramref name="count"/> file deletions throw, as if the storage were unavailable.</summary>
    public void FailNextFileDeletes(int count) => Interlocked.Exchange(ref _failingFileDeletes, count);

    /// <summary>Makes any save that deletes a document fail, as if the database transaction aborted.</summary>
    public bool FailDocumentDeletion { get; set; }

    internal bool ShouldFailFileDelete()
    {
        while (true)
        {
            var remaining = Volatile.Read(ref _failingFileDeletes);
            if (remaining <= 0)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _failingFileDeletes, remaining - 1, remaining) == remaining)
            {
                return true;
            }
        }
    }

    public void Reset()
    {
        FailNextFileDeletes(0);
        FailDocumentDeletion = false;
    }
}

/// <summary>Wraps the real file storage and fails deletions on demand.</summary>
internal sealed class FaultyFileStorage(IFileStorage inner, FaultInjection faults) : IFileStorage
{
    public Task SaveAsync(string key, Stream content, CancellationToken cancellationToken) => inner.SaveAsync(key, content, cancellationToken);

    public Task<Stream> OpenReadAsync(string key, CancellationToken cancellationToken) => inner.OpenReadAsync(key, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) =>
        faults.ShouldFailFileDelete()
            ? throw new IOException("Simulated storage outage")
            : inner.DeleteAsync(key, cancellationToken);
}

/// <summary>Aborts saves that delete a document when <see cref="FaultInjection.FailDocumentDeletion"/> is set.</summary>
internal sealed class DocumentDeletionFailure(FaultInjection faults) : SaveChangesInterceptor
{
    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        if (faults.FailDocumentDeletion &&
            eventData.Context!.ChangeTracker.Entries<Document>().Any(e => e.State == EntityState.Deleted))
        {
            throw new DbUpdateException("Simulated database failure while deleting a draft");
        }

        return base.SavingChangesAsync(eventData, result, cancellationToken);
    }
}
