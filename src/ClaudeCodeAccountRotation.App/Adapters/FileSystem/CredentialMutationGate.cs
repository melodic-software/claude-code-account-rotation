namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed class CredentialMutationGate : IDisposable
{
    private readonly SemaphoreSlim _permit = new(1, 1);

    public async Task<IDisposable> AcquireAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await TryAcquireAsync(timeout, cancellationToken)
        ?? throw new TimeoutException("another credential mutation is in progress; try again in a moment");

    public async Task<IDisposable?> TryAcquireAsync(TimeSpan timeout, CancellationToken cancellationToken) =>
        await _permit.WaitAsync(timeout, cancellationToken) ? new Permit(_permit) : null;

    public void Dispose() => _permit.Dispose();

    private sealed class Permit(SemaphoreSlim permit) : IDisposable
    {
        private bool _released;

        public void Dispose()
        {
            if (_released)
            {
                return;
            }

            _released = true;
            try
            {
                permit.Release();
            }
            catch (ObjectDisposedException exception)
            {
                _ = exception;
            }
        }
    }
}
