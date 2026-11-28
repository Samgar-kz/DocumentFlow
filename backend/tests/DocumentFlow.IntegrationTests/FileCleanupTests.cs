using System.Net;
using DocumentFlow.Application.Common;
using DocumentFlow.Application.Documents;
using DocumentFlow.Application.Files;
using DocumentFlow.Domain.Audit;
using DocumentFlow.Domain.Files;
using DocumentFlow.Infrastructure.Persistence;
using DocumentFlow.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DocumentFlow.IntegrationTests;

/// <summary>Deleting a draft queues its files for deletion in the same transaction; cleanup retries until they are gone.</summary>
[Collection(ApiCollection.Name)]
public sealed class FileCleanupTests(ApiFactory factory) : IDisposable
{
    public void Dispose() => factory.Faults.Reset();

    [Fact]
    public async Task A_failed_file_deletion_stays_queued_until_a_retry_removes_it()
    {
        var (owner, ownerUser) = await factory.CreateUserAsync();
        var document = await CreateDraftWithVersionsAsync(owner, versions: 3);
        var keys = await StorageKeysAsync(document.Id);
        Assert.Equal(3, keys.Count);
        Assert.All(keys, key => Assert.True(File.Exists(StoredPath(key))));

        factory.Faults.FailNextFileDeletes(1);
        var response = await owner.DeleteAsync($"/api/documents/{document.Id}");

        // The draft is deleted even though one of its files could not be removed yet.
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync($"/api/documents/{document.Id}")).StatusCode);

        var admin = await factory.LoginAsync(ApiFactory.AdminEmail, ApiFactory.Password);
        var trail = await (await admin.GetAsync($"/api/admin/audit?documentId={document.Id}")).ReadAsync<PagedResult<ActivityDto>>();
        Assert.Contains(trail.Items, a => a.Action == AuditAction.Deleted && a.Actor!.Id == ownerUser.Id);

        // The outstanding work survives: one queue entry, still holding the file that failed.
        var pending = Assert.Single(await PendingAsync(document.Id));
        Assert.Equal(1, pending.Attempts);
        Assert.Contains("Simulated storage outage", pending.LastError, StringComparison.Ordinal);
        Assert.True(pending.NextAttemptAt > DateTimeOffset.UtcNow, "A failed attempt is retried later, not immediately.");
        Assert.Contains(pending.StorageKey, keys);
        Assert.Equal([pending.StorageKey], keys.Where(key => File.Exists(StoredPath(key))));

        // A run before the retry is due leaves the entry alone.
        await RunCleanupAsync();
        Assert.Single(await PendingAsync(document.Id));

        await MakeDueAsync(document.Id);
        var result = await RunCleanupAsync();

        Assert.True(result.Deleted >= 1);
        Assert.Empty(await PendingAsync(document.Id));
        Assert.All(keys, key => Assert.False(File.Exists(StoredPath(key))));
    }

    [Fact]
    public async Task A_failed_database_transaction_keeps_the_draft_and_its_files()
    {
        var (owner, _) = await factory.CreateUserAsync();
        var document = await CreateDraftWithVersionsAsync(owner, versions: 2);
        var keys = await StorageKeysAsync(document.Id);

        factory.Faults.FailDocumentDeletion = true;
        var response = await owner.DeleteAsync($"/api/documents/{document.Id}");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var detail = await (await owner.GetAsync($"/api/documents/{document.Id}")).ReadAsync<DocumentDetailDto>();
        Assert.Equal(2, detail.Versions.Count);
        Assert.All(keys, key => Assert.True(File.Exists(StoredPath(key))));
        Assert.Empty(await PendingAsync(document.Id));

        // Once the database recovers, the same request succeeds and removes everything.
        factory.Faults.FailDocumentDeletion = false;
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/api/documents/{document.Id}")).StatusCode);
        Assert.Empty(await PendingAsync(document.Id));
        Assert.All(keys, key => Assert.False(File.Exists(StoredPath(key))));
    }

    [Fact]
    public async Task Cleanup_completes_an_entry_whose_file_is_already_gone()
    {
        // E.g. a previous run deleted the file and stopped before removing its queue entry.
        var documentId = Guid.CreateVersion7();
        var entry = new PendingFileDeletion($"{documentId:N}/{Guid.CreateVersion7():N}.pdf", documentId, DateTimeOffset.UtcNow);
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.PendingFileDeletions.Add(entry);
            await db.SaveChangesAsync();
        }

        Assert.False(File.Exists(StoredPath(entry.StorageKey)));
        Assert.Equal(new FileCleanupResult(1, 0), await RunCleanupAsync([entry.Id]));
        Assert.Empty(await PendingAsync(documentId));

        // Running again is a no-op.
        Assert.Equal(new FileCleanupResult(0, 0), await RunCleanupAsync([entry.Id]));
    }

    private static async Task<DocumentDetailDto> CreateDraftWithVersionsAsync(HttpClient owner, int versions)
    {
        var document = await (await owner.PostAsync("/api/documents", ApiFactory.DocumentForm("Lease renewal"))).ReadAsync<DocumentDetailDto>();
        for (var number = 2; number <= versions; number++)
        {
            using var form = new MultipartFormDataContent
            {
                { new ByteArrayContent(ApiFactory.SamplePdf), "file", $"lease-v{number}.pdf" },
            };
            document = await (await owner.PostAsync($"/api/documents/{document.Id}/versions", form)).ReadAsync<DocumentDetailDto>();
        }

        Assert.Equal(versions, document.Versions.Count);
        return document;
    }

    private string StoredPath(string key) => Path.Combine(factory.StorageRoot, key);

    private async Task<List<string>> StorageKeysAsync(Guid documentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.DocumentVersions.Where(v => v.DocumentId == documentId).Select(v => v.StorageKey).ToListAsync();
    }

    private async Task<List<PendingFileDeletion>> PendingAsync(Guid documentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.PendingFileDeletions.AsNoTracking().Where(p => p.DocumentId == documentId).ToListAsync();
    }

    private async Task MakeDueAsync(Guid documentId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.PendingFileDeletions
            .Where(p => p.DocumentId == documentId)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.NextAttemptAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
    }

    /// <summary>Runs cleanup the way the background worker does: in its own scope.</summary>
    private async Task<FileCleanupResult> RunCleanupAsync(IReadOnlyCollection<Guid>? ids = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var cleanup = scope.ServiceProvider.GetRequiredService<FileCleanupService>();
        return ids is null
            ? await cleanup.RunDueAsync(CancellationToken.None)
            : await cleanup.RunAsync(ids, CancellationToken.None);
    }
}
