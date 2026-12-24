using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

internal sealed class DelegatingPairStore(ICredentialPairStore inner) : ICredentialPairStore
{
    public Action? AfterPark { get; init; }

    public Func<Task>? AfterParkAsync { get; init; }

    public Action? BeforeUnpark { get; init; }

    public Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken) => inner.ReadLiveAsync(cancellationToken);

    public Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken) => inner.ReadParkedAsync(folderPath, cancellationToken);

    public async Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken)
    {
        await inner.MoveLiveToParkedAsync(folderPath, cancellationToken);
        AfterPark?.Invoke();
        if (AfterParkAsync is not null)
        {
            await AfterParkAsync();
        }
    }

    public Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken)
    {
        BeforeUnpark?.Invoke();
        return inner.MoveParkedToLiveAsync(folderPath, cancellationToken);
    }

    public Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken) => inner.MoveParkedToQuarantineAsync(folderPath, destinationDirectory, cancellationToken);

    public Task<Result<Unit, string>> WriteParkedAsync(string folderPath, CredentialPair pair, RefreshTokenFingerprint expected, CancellationToken cancellationToken) => inner.WriteParkedAsync(folderPath, pair, expected, cancellationToken);

    public Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken) => inner.AcquireRefreshLockAsync(waitBound, cancellationToken);

    public string? FreshLockFileName(TimeSpan maxAge) => inner.FreshLockFileName(maxAge);
}
