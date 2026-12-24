using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Identity;
using Microsoft.Extensions.Logging;

namespace ClaudeCodeAccountRotation.App.Adapters.FileSystem;

internal sealed partial class ProfileFolderStore
{
    public const string ProfileFileName = "profile.json";
    private const string StateFileName = ".claude.json";

    private static readonly string[] _keptOnPrune =
    [
        FileSystemCredentialPairStore.FileName,
        ProfileFileName,
        HolderRecordFile.FileName,
        SupersededFamilyFile.FileName,
        SessionFamilyStore.SessionsDirectoryName,
    ];

    private readonly string _profilesRoot;
    private readonly ILogger<ProfileFolderStore> _logger;

    private readonly ConcurrentDictionary<string, byte> _discovered;

    public ProfileFolderStore(string profilesRoot, ILogger<ProfileFolderStore> logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(profilesRoot);
        ArgumentNullException.ThrowIfNull(logger);
        _profilesRoot = Path.GetFullPath(profilesRoot);
        _logger = logger;
        _discovered = new ConcurrentDictionary<string, byte>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    }

    public async Task<IReadOnlyList<ParkedProfile>> ListAsync(CancellationToken cancellationToken)
    {
        List<ParkedProfile> profiles = [];
        if (DirectoryLinks.ItselfALink(_profilesRoot))
        {
            throw new ArgumentException("The profiles root is a junction or symbolic link; credentials are not stored through one.");
        }

        if (!Directory.Exists(_profilesRoot))
        {
            return profiles;
        }

        foreach (string folder in Directory.EnumerateDirectories(_profilesRoot))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (DirectoryLinks.ItselfALink(folder))
            {
                continue;
            }

            OAuthAccountBlock? account = await ReadAccountInFolderAsync(folder, cancellationToken);
            if (account?.Email is not AccountEmail email)
            {
                continue;
            }

            _discovered[folder] = 0;
            profiles.Add(new ParkedProfile(email, folder, HasCredentials(folder), account));
        }

        profiles.Sort(static (left, right) => string.CompareOrdinal(left.Email.Value, right.Email.Value));
        return profiles;
    }

    public string ProfilesRoot => _profilesRoot;

    public string FolderPathFor(AccountEmail email) => Path.Combine(_profilesRoot, ProfileFolderName.FromEmail(email));

    public async Task<ParkedProfile> EnsureFolderAsync(AccountEmail email, CancellationToken cancellationToken)
    {
        string folder = UnderRoot(FolderPathFor(email));
        Directory.CreateDirectory(folder);
        _discovered[folder] = 0;
        OAuthAccountBlock? account = await ReadAccountInFolderAsync(folder, cancellationToken);
        return new ParkedProfile(email, folder, HasCredentials(folder), account);
    }

    public Task WriteProfileAsync(string folderPath, OAuthAccountBlock account, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(account);
        return AtomicJsonFile.WriteAsync(Path.Combine(UnderRoot(folderPath), ProfileFileName), account.Raw, cancellationToken);
    }

    public async Task DeleteFolderAsync(string folderPath, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string folder = UnderRoot(folderPath);
        if (!_discovered.ContainsKey(folder))
        {
            throw new InvalidOperationException("Refusing to delete " + folder + ": only a folder discovered by listing the profiles root can be deleted.");
        }

        string account = await AccountForAuditAsync(folder, cancellationToken);
        try
        {
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            LogCredentialFolderDeleteFailed(account);
            throw;
        }

        _discovered.TryRemove(folder, out _);
        LogCredentialFolderDeleted(account);
    }

    public async Task PruneLoginResidueAsync(string folderPath, CancellationToken cancellationToken)
    {
        string folder = UnderRoot(folderPath);
        string profilePath = Path.Combine(folder, ProfileFileName);
        if (!File.Exists(profilePath))
        {
            OAuthAccountBlock? account = await ReadAccountInFolderAsync(folder, cancellationToken);
            if (account is not null)
            {
                await AtomicJsonFile.WriteAsync(profilePath, account.Raw, cancellationToken);
            }
        }

        DeleteLoginResidue(folder, cancellationToken);
    }

    public void DiscardLoginResidue(string folderPath) =>
        DeleteLoginResidue(UnderRoot(folderPath), CancellationToken.None);

    public async Task DiscardPrimaryLoginAsync(string folderPath, CancellationToken cancellationToken)
    {
        string folder = UnderRoot(folderPath);
        if (!Directory.Exists(folder))
        {
            return;
        }

        if (SessionFamilyStore.ListFamilyIds(folder).Count > 1)
        {
            string credentialsPath = Path.Combine(folder, FileSystemCredentialPairStore.FileName);
            if (File.Exists(credentialsPath))
            {
                File.Delete(credentialsPath);
            }

            DeleteLoginResidue(folder, cancellationToken);
            return;
        }

        await DeleteFolderAsync(folder, cancellationToken);
    }

    private static void DeleteLoginResidue(string folder, CancellationToken cancellationToken)
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(folder))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_keptOnPrune.Contains(Path.GetFileName(entry), StringComparer.Ordinal))
            {
                continue;
            }

            if (Directory.Exists(entry))
            {
                Directory.Delete(entry, recursive: true);
            }
            else
            {
                File.Delete(entry);
            }
        }
    }

    public Task<OAuthAccountBlock?> ReadAccountAsync(string folderPath, CancellationToken cancellationToken) =>
        ReadAccountInFolderAsync(UnderRoot(folderPath), cancellationToken);

    public async Task<bool> AdoptFreshLoginAsync(string folderPath, CancellationToken cancellationToken)
    {
        string folder = UnderRoot(folderPath);
        _discovered[folder] = 0;
        if (await ReadStateFileAccountAsync(folder, cancellationToken) is not OAuthAccountBlock fresh)
        {
            return false;
        }

        await AtomicJsonFile.WriteAsync(Path.Combine(folder, ProfileFileName), fresh.Raw, cancellationToken);
        await PruneLoginResidueAsync(folder, cancellationToken);
        return true;
    }

    internal static bool HasCredentials(string folder) =>
        File.Exists(Path.Combine(folder, FileSystemCredentialPairStore.FileName));

    private static async Task<OAuthAccountBlock?> ReadAccountInFolderAsync(string folder, CancellationToken cancellationToken)
    {
        string profilePath = Path.Combine(folder, ProfileFileName);
        if (File.Exists(profilePath))
        {
            return await ReadObjectAsync(profilePath, cancellationToken) is JsonObject profile ? OAuthAccountBlock.FromJson(profile) : null;
        }

        return await ReadStateFileAccountAsync(folder, cancellationToken);
    }

    private static async Task<OAuthAccountBlock?> ReadStateFileAccountAsync(string folder, CancellationToken cancellationToken)
    {
        string statePath = Path.Combine(folder, StateFileName);
        if (!File.Exists(statePath))
        {
            return null;
        }

        return await ReadObjectAsync(statePath, cancellationToken) is JsonObject state && state["oauthAccount"] is JsonObject block
            ? OAuthAccountBlock.FromJson(block)
            : null;
    }

    private static async Task<JsonObject?> ReadObjectAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            byte[] bytes = await SharedFileReader.ReadAllBytesAsync(path, cancellationToken);
            return JsonNode.Parse(bytes) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private static async Task<string> AccountForAuditAsync(string folder, CancellationToken cancellationToken)
    {
        try
        {
            if (await ReadAccountInFolderAsync(folder, cancellationToken) is { Email: AccountEmail email })
            {
                return email.Value;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _ = exception;
        }

        Result<AccountEmail, string> parsed = AccountEmail.Parse(Path.GetFileName(folder));
        return parsed.IsSuccess ? parsed.Value.Value : "unknown";
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "credential folder for {Account} deleted")]
    private partial void LogCredentialFolderDeleted(string account);

    [LoggerMessage(Level = LogLevel.Warning, Message = "credential folder for {Account} could not be deleted")]
    private partial void LogCredentialFolderDeleteFailed(string account);

    private string UnderRoot(string folderPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderPath);
        Result<string, string> child = DirectoryLinks.DirectChild(_profilesRoot, folderPath);
        if (child.IsFailure)
        {
            throw new ArgumentException(child.Error, nameof(folderPath));
        }

        return child.Value;
    }
}
