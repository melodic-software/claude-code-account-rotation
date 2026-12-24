namespace ClaudeCodeAccountRotation.App.Adapters.Process;

internal sealed class GhWriteGate(TimeProvider clock) : IDisposable
{
    // GitHub asks for at least one second between writes:
    // https://docs.github.com/en/rest/using-the-rest-api/best-practices-for-using-the-rest-api#pause-between-mutative-requests
    public static readonly TimeSpan Spacing = TimeSpan.FromSeconds(1);

    private readonly SemaphoreSlim _writes = new(1, 1);
    private long? _lastWriteEnded;

    public async Task<T> RunAsync<T>(Func<Task<T>> write, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(write);
        await _writes.WaitAsync(cancellationToken);
        try
        {
            while (_lastWriteEnded is long ended && Spacing - clock.GetElapsedTime(ended) is { Ticks: > 0 } wait)
            {
                await Task.Delay(wait, clock, cancellationToken);
            }

            return await write();
        }
        finally
        {
            _lastWriteEnded = clock.GetTimestamp();
            _writes.Release();
        }
    }

    public void Dispose() => _writes.Dispose();
}
