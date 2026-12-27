using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Fleet;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Peers;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Tests.Observability;

internal sealed class StubPeerInstance(SideName side, PeerDashboard dashboard) : IPeerRotationInstance
{
    public SideName Side => side;

    public static Peer WslLive(AccountEmail live) =>
        new(
            new StubPeerInstance(SideName.Wsl, new PeerDashboard(SideName.Wsl, live, LiveFingerprint: null, ImportJournalStep: null, Version: "test")),
            Host: null,
            StorePathFromPeer: "/mnt/c/store");

    public Task<Result<PeerDashboard, string>> ReadDashboardAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<PeerDashboard, string>.Success(dashboard));

    public Task<Result<ImportAnswer, string>> ImportAsync(ImportRequest request, CancellationToken cancellationToken) =>
        Task.FromResult(Result<ImportAnswer, string>.Failure("stub"));

    public Task<Result<ImportResult, string>> CommitImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
        Task.FromResult(Result<ImportResult, string>.Failure("stub"));

    public Task<Result<Unit, string>> AbortImportAsync(AccountEmail email, CancellationToken cancellationToken) =>
        Task.FromResult(Result<Unit, string>.Failure("stub"));

    public Task<Result<ImportStatus, string>> ImportStatusAsync(AccountEmail email, CancellationToken cancellationToken) =>
        Task.FromResult(Result<ImportStatus, string>.Failure("stub"));

    public Task<Result<string, string>> ShutdownAsync(CancellationToken cancellationToken) =>
        Task.FromResult(Result<string, string>.Success("ok"));

    public Task<Result<LogOutAnswer, string>> LogOutAsync(AccountEmail email, CancellationToken cancellationToken) =>
        Task.FromResult(Result<LogOutAnswer, string>.Failure("stub"));

    public Task<Result<PeerUsageRead, string>> ReadUsageAsync(AccountEmail email, RefreshTokenFingerprint? expected, CancellationToken cancellationToken) =>
        Task.FromResult(Result<PeerUsageRead, string>.Failure("stub"));
}
