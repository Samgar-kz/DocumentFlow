using DocumentFlow.Domain.Common;
using DocumentFlow.Domain.Files;

namespace DocumentFlow.UnitTests;

public sealed class PendingFileDeletionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void New_entries_are_due_immediately()
    {
        var entry = new PendingFileDeletion("doc/file.pdf", Guid.CreateVersion7(), Now);

        Assert.Equal(Now, entry.NextAttemptAt);
        Assert.Equal(0, entry.Attempts);
    }

    [Fact]
    public void Failures_back_off_exponentially_up_to_an_hour()
    {
        var entry = new PendingFileDeletion("doc/file.pdf", Guid.CreateVersion7(), Now);
        var delays = new List<TimeSpan>();

        for (var i = 0; i < 9; i++)
        {
            entry.RecordFailure("storage unavailable", Now);
            delays.Add(entry.NextAttemptAt - Now);
        }

        Assert.Equal(
            [30, 60, 120, 240, 480, 960, 1920, 3600, 3600],
            delays.Select(d => (int)d.TotalSeconds));
        Assert.Equal(9, entry.Attempts);
    }

    [Fact]
    public void Long_errors_are_truncated()
    {
        var entry = new PendingFileDeletion("doc/file.pdf", Guid.CreateVersion7(), Now);

        entry.RecordFailure(new string('x', 2000), Now);

        Assert.Equal(PendingFileDeletion.ErrorMaxLength, entry.LastError!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void A_storage_key_is_required(string key) =>
        Assert.Throws<DomainException>(() => new PendingFileDeletion(key, Guid.CreateVersion7(), Now));
}
