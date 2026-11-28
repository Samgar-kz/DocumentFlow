using DocumentFlow.Domain.Common;

namespace DocumentFlow.Domain.Files;

/// <summary>
/// A stored file that must be deleted. Written in the same transaction as the change that makes the
/// file obsolete (e.g. deleting a draft), so the work survives storage failures and process restarts.
/// The entry is removed only after the file is gone.
/// </summary>
public sealed class PendingFileDeletion : Entity
{
    public const int StorageKeyMaxLength = 200;
    public const int ErrorMaxLength = 500;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(1);

    private PendingFileDeletion()
    {
        // Required by EF Core.
    }

    public PendingFileDeletion(string storageKey, Guid documentId, DateTimeOffset createdAt)
    {
        if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Length > StorageKeyMaxLength)
        {
            throw new DomainException("A valid storage key is required.");
        }

        StorageKey = storageKey;
        DocumentId = documentId;
        CreatedAt = createdAt;
        NextAttemptAt = createdAt;
    }

    public string StorageKey { get; private set; } = string.Empty;

    /// <summary>The document the file belonged to (kept for diagnostics; the document may no longer exist).</summary>
    public Guid DocumentId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    /// <summary>Records a failed attempt and schedules the next one with exponential backoff (30 s, 1 min, 2 min … up to 1 h).</summary>
    public void RecordFailure(string error, DateTimeOffset at)
    {
        Attempts++;
        LastError = error.Length > ErrorMaxLength ? error[..ErrorMaxLength] : error;
        var delay = TimeSpan.FromSeconds(30 * Math.Pow(2, Math.Min(Attempts - 1, 10)));
        NextAttemptAt = at + (delay < MaxBackoff ? delay : MaxBackoff);
    }
}
