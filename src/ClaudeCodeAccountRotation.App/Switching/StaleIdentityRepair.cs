using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Switching;

internal interface IStaleIdentityRepair
{
    Task<IdentityRepair> RepairStaleIdentityAsync(CancellationToken cancellationToken);

    Task<IdentityRepair> RepairStaleIdentityAsync(TimeSpan gateWait, CancellationToken cancellationToken);
}

internal sealed partial class StaleIdentityRepair
{
    private readonly CredentialMutationGate _gate;
    private readonly ClaudeStateFile _stateFile;
    private readonly LiveOwnerRecord _owner;
    private readonly Func<CancellationToken, Task<RefreshTokenFingerprint?>> _liveFingerprint;
    private readonly Func<AccountEmail, CancellationToken, Task<OAuthAccountBlock?>> _storedBlock;
    private readonly Func<CancellationToken, Task<bool>> _transactionOpen;
    private readonly ILogger _logger;

    public StaleIdentityRepair(
        CredentialMutationGate gate,
        ClaudeStateFile stateFile,
        LiveOwnerRecord owner,
        Func<CancellationToken, Task<RefreshTokenFingerprint?>> liveFingerprint,
        Func<AccountEmail, CancellationToken, Task<OAuthAccountBlock?>> storedBlock,
        Func<CancellationToken, Task<bool>> transactionOpen,
        ILogger logger)
    {
        _gate = gate;
        _stateFile = stateFile;
        _owner = owner;
        _liveFingerprint = liveFingerprint;
        _storedBlock = storedBlock;
        _transactionOpen = transactionOpen;
        _logger = logger;
    }

    public async Task<IdentityRepair> RepairAsync(TimeSpan gateWait, CancellationToken cancellationToken)
    {
        using IDisposable? permit = await _gate.TryAcquireAsync(gateWait, cancellationToken);
        return permit is null
            ? IdentityRepair.Busy
            : await RepairUnderGateAsync(cancellationToken);
    }

    public async Task<IdentityRepair> RepairUnderGateAsync(CancellationToken cancellationToken)
    {
        if (await _transactionOpen(cancellationToken))
        {
            return IdentityRepair.NotNeeded;
        }

        if (await _liveFingerprint(cancellationToken) is not RefreshTokenFingerprint fingerprint)
        {
            return IdentityRepair.NotNeeded;
        }

        OAuthAccountBlock? named = await _stateFile.ReadAccountBlockAsync(cancellationToken);
        if (await _owner.ResolveAsync(fingerprint, named, cancellationToken) is not LiveOwner owner || named?.Email == owner.Email)
        {
            return IdentityRepair.NotNeeded;
        }

        OAuthAccountBlock? block = owner.Account ?? await _storedBlock(owner.Email, cancellationToken);
        if (block?.Email != owner.Email)
        {
            LogRepairImpossible(owner.Email.Value, named?.Email?.Value ?? "(none)");
            return IdentityRepair.NoProfileBlock;
        }

        await _stateFile.PatchAccountBlockAsync(block, CancellationToken.None);
        LogRepatched(owner.Email.Value, named?.Email?.Value ?? "(none)");
        return IdentityRepair.Repatched;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "state file re-patched to {Owner}: a session had written back its older block naming {Named}")]
    private partial void LogRepatched(string owner, string named);

    [LoggerMessage(Level = LogLevel.Warning, Message = "state file names {Named} but the live pair belongs to {Owner}, and no account block for {Owner} is recorded or stored to restore it from")]
    private partial void LogRepairImpossible(string owner, string named);
}
