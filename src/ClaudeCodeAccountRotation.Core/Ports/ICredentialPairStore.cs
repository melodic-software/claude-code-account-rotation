using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Ports;

public interface ICredentialPairStore
{
    Task<CredentialPair?> ReadLiveAsync(CancellationToken cancellationToken);

    Task<CredentialPair?> ReadParkedAsync(string folderPath, CancellationToken cancellationToken);

    Task MoveLiveToParkedAsync(string folderPath, CancellationToken cancellationToken);

    Task MoveParkedToLiveAsync(string folderPath, CancellationToken cancellationToken);

    Task MoveParkedToQuarantineAsync(string folderPath, string destinationDirectory, CancellationToken cancellationToken);

    Task<Result<Unit, string>> WriteParkedAsync(
        string folderPath,
        CredentialPair pair,
        RefreshTokenFingerprint expected,
        CancellationToken cancellationToken);

    Task<Result<IAsyncDisposable, string>> AcquireRefreshLockAsync(TimeSpan waitBound, CancellationToken cancellationToken);

    string? FreshLockFileName(TimeSpan maxAge);
}
