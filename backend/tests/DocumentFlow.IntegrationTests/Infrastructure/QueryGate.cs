using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DocumentFlow.IntegrationTests.Infrastructure;

/// <summary>
/// Test-only starting gate for race conditions. When armed, every query carrying the given SQL
/// tag waits until the expected number of requests have reached it (or the timeout passes), so
/// competing requests read the same state at the same moment. A correct implementation that
/// serialises the work makes the later request wait before it reaches the gate; the earlier one
/// then proceeds after the timeout.
/// </summary>
public sealed class QueryGate : DbCommandInterceptor
{
    private readonly Lock _sync = new();
    private string? _tag;
    private int _expected;
    private int _arrived;
    private TimeSpan _timeout;
    private TaskCompletionSource? _allArrived;

    public int Arrivals
    {
        get { lock (_sync) { return _arrived; } }
    }

    public void Arm(string tag, int participants, TimeSpan timeout)
    {
        lock (_sync)
        {
            _tag = tag;
            _expected = participants;
            _arrived = 0;
            _timeout = timeout;
            _allArrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
    }

    public void Disarm()
    {
        lock (_sync)
        {
            _allArrived?.TrySetResult();
            _allArrived = null;
            _tag = null;
        }
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command,
        CommandEventData eventData,
        InterceptionResult<DbDataReader> result,
        CancellationToken cancellationToken = default)
    {
        Task? wait = null;
        TimeSpan timeout;
        lock (_sync)
        {
            timeout = _timeout;
            if (_allArrived is not null && _tag is not null && command.CommandText.Contains(_tag, StringComparison.Ordinal))
            {
                _arrived++;
                if (_arrived >= _expected)
                {
                    _allArrived.TrySetResult();
                }

                wait = _allArrived.Task;
            }
        }

        if (wait is not null)
        {
            await Task.WhenAny(wait, Task.Delay(timeout, cancellationToken));
        }

        return result;
    }
}
