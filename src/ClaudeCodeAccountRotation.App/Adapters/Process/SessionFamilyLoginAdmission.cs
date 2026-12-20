using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.App.Accounts;
using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Adapters.Process;

/// <summary>
/// Judges a completed secondary session-family login staged in an isolated
/// directory: verifies tier admission, confirms the signed-in email matches the
/// target account, proves the new <see cref="RefreshTokenFingerprint"/> is
/// distinct from every existing session family (live, parked, held, and
/// superseded), atomically promotes <c>.credentials.json</c> into
/// <c>sessions/&lt;familyId&gt;/.credentials.json</c> by same-volume rename, and
/// cleans up the staging directory.
/// </summary>
internal sealed class SessionFamilyLoginAdmission(
    ProfileFolderStore profiles,
    SessionFamilyStore sessionFamilies,
    ICredentialPairStore? pairs,
    IClaudeCliAuthStatus authStatus,
    IClaudeCliLogout logout,
    SubscriptionTierPolicy tierPolicy)
{
    public async Task<(LoginSessionState State, string Message)> AdmitAsync(
        AccountEmail expectedEmail,
        SessionFamilyId familyId,
        string stagingFolder,
        CancellationToken cancellationToken)
    {
        try
        {
            (SubscriptionTierVerdict verdict, string? reason, AccountEmail? signedInAs) =
                await ParkedFolderAdmission.JudgeFreshLoginAsync(stagingFolder, authStatus, tierPolicy, cancellationToken);

            if (signedInAs is AccountEmail other && other != expectedEmail)
            {
                return (
                    LoginSessionState.Failed,
                    "That login was refused: the browser signed in as " + other.Value + ", not " + expectedEmail.Value
                        + ". Log in again and pick " + expectedEmail.Value + " at the sign-in step.");
            }

            if (signedInAs is null || verdict != SubscriptionTierVerdict.Admitted)
            {
                _ = await logout.LogoutAsync(stagingFolder, cancellationToken);
                string why = signedInAs is null
                    ? "the CLI did not report which address signed in, and a login that cannot be tied to this row is refused rather than admitted"
                    : reason ?? "the CLI did not report what kind of account signed in, and a tier that cannot be read is refused rather than admitted";
                return (LoginSessionState.Failed, "That login was refused: " + why + ".");
            }

            Result<CredentialPair, string> stagedPair = await ReadStagedPairAsync(stagingFolder, cancellationToken);
            if (stagedPair.IsFailure)
            {
                return (LoginSessionState.Failed, "That login wrote unreadable credentials: " + stagedPair.Error + ".");
            }

            CredentialPair? livePair = await TryReadLivePairAsync(cancellationToken);
            HashSet<RefreshTokenFingerprint> existing = await sessionFamilies.CollectKnownFingerprintsAsync(
                expectedEmail, livePair, pairs, cancellationToken);
            if (existing.Contains(stagedPair.Value.Fingerprint))
            {
                return (
                    LoginSessionState.Failed,
                    "That login returned the same refresh-token family as an existing session for "
                        + expectedEmail.Value + "; sign in again to create an independent session.");
            }

            ParkedProfile accountProfile = await profiles.EnsureFolderAsync(expectedEmail, cancellationToken);
            if (!File.Exists(Path.Combine(accountProfile.FolderPath, ProfileFolderStore.ProfileFileName))
                && await ReadStagedAccountBlockAsync(stagingFolder, cancellationToken) is OAuthAccountBlock block)
            {
                await profiles.WriteProfileAsync(accountProfile.FolderPath, block, cancellationToken);
            }

            Result<string, string> moved = await sessionFamilies.MoveStagedCredentialToFamilyAsync(
                stagingFolder,
                accountProfile.FolderPath,
                familyId,
                cancellationToken);
            if (moved.IsFailure)
            {
                return (LoginSessionState.Failed, "That login could not be saved: " + moved.Error);
            }

            return (LoginSessionState.Completed, "Added session " + familyId.Value + " for " + expectedEmail.Value + ".");
        }
        finally
        {
            CleanupStagingFolder(stagingFolder);
        }
    }

    public static void CleanupStagingFolder(string stagingFolder)
    {
        try
        {
            if (Directory.Exists(stagingFolder))
            {
                Directory.Delete(stagingFolder, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _ = exception;
        }
    }

    private async Task<CredentialPair?> TryReadLivePairAsync(CancellationToken cancellationToken)
    {
        if (pairs is null)
        {
            return null;
        }

        try
        {
            return await pairs.ReadLiveAsync(cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static async Task<Result<CredentialPair, string>> ReadStagedPairAsync(string folder, CancellationToken cancellationToken)
    {
        string path = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
        if (!File.Exists(path))
        {
            return Result<CredentialPair, string>.Failure("credential file is missing");
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            return JsonNode.Parse(bytes) is JsonObject raw
                ? CredentialPair.FromJson(raw)
                : Result<CredentialPair, string>.Failure("credential file is not a JSON object");
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return Result<CredentialPair, string>.Failure(exception.Message);
        }
    }

    private static async Task<OAuthAccountBlock?> ReadStagedAccountBlockAsync(string folder, CancellationToken cancellationToken)
    {
        string statePath = Path.Combine(folder, ".claude.json");
        if (!File.Exists(statePath))
        {
            return null;
        }

        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(statePath, cancellationToken);
            return JsonNode.Parse(bytes) is JsonObject state && state["oauthAccount"] is JsonObject block
                ? OAuthAccountBlock.FromJson(block)
                : null;
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
