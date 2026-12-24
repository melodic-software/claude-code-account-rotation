using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal static class ParkedFolderAdmission
{
    public static async Task<(SubscriptionTierVerdict Verdict, string? Reason, AccountEmail? SignedInAs)> JudgeFreshLoginAsync(
        string folderPath,
        IClaudeCliAuthStatus cli,
        SubscriptionTierPolicy tierPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(tierPolicy);
        Result<ClaudeAuthStatus, string> read = await cli.ReadAsync(folderPath, cancellationToken);
        ClaudeAuthStatus? status = read.IsSuccess ? read.Value : null;
        (SubscriptionTierVerdict verdict, string? reason) = tierPolicy.Evaluate(status, account: null);
        AccountEmail? signedInAs =
            status is { LoggedIn: true, Email: string address } && AccountEmail.Parse(address) is { IsSuccess: true } parsed
                ? parsed.Value
                : null;
        return (verdict, reason, signedInAs);
    }

    public static async Task<(SubscriptionTierVerdict Verdict, string? Reason)> JudgeAsync(
        string folderPath,
        ProfileFolderStore profiles,
        IClaudeCliAuthStatus cli,
        SubscriptionTierPolicy tierPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profiles);
        ArgumentNullException.ThrowIfNull(cli);
        ArgumentNullException.ThrowIfNull(tierPolicy);
        OAuthAccountBlock? account = await ReadAccountAsync(profiles, folderPath, cancellationToken);
        if (!File.Exists(Path.Combine(folderPath, FileSystemCredentialPairStore.FileName)))
        {
            return tierPolicy.Evaluate(null, account);
        }

        Result<ClaudeAuthStatus, string> status = await cli.ReadAsync(folderPath, cancellationToken);
        return tierPolicy.Evaluate(status.IsSuccess ? status.Value : null, account);
    }

    internal static async Task<OAuthAccountBlock?> ReadAccountAsync(ProfileFolderStore profiles, string folderPath, CancellationToken cancellationToken)
    {
        try
        {
            return await profiles.ReadAccountAsync(folderPath, cancellationToken);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
