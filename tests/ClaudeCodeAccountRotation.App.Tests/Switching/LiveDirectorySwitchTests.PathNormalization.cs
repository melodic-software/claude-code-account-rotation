using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Switching;
using Microsoft.Extensions.Logging.Abstractions;

namespace ClaudeCodeAccountRotation.App.Tests.Switching;

public sealed partial class LiveDirectorySwitchTests
{
    [Fact]
    public async Task RelativeLiveConfigDirectoryMatchingTargetProfileIsRefusedAsTargetIsLiveDirectory()
    {
        string localRoot = Path.Combine(Environment.CurrentDirectory, ".tmp-rel-live-" + Guid.NewGuid().ToString("N"));
        string profilesRoot = Path.Combine(localRoot, "profiles");
        string targetFolder = Path.Combine(profilesRoot, "b@example.com");
        try
        {
            Directory.CreateDirectory(targetFolder);
            await CredentialFiles.WriteAsync(targetFolder, "refresh-b", Token);
            await File.WriteAllTextAsync(Path.Combine(targetFolder, "profile.json"), AccountJson("b@example.com").ToJsonString(), Token);
            await WriteStateFileAsync("a@example.com");
            string relativeLive = Path.GetRelativePath(Environment.CurrentDirectory, targetFolder);
            Path.IsPathRooted(relativeLive).ShouldBeFalse();

            SwitchOptions options = new(relativeLive, _stateFilePath, profilesRoot, _appData, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(200));
            FileSystemCredentialPairStore store = new(relativeLive, profilesRoot, TimeProvider.System);
            ProfileFolderStore folders = new(profilesRoot, NullLogger<ProfileFolderStore>.Instance);
            NoLoginsRunning runner = new();
            App.Adapters.Platform.ManagedLoginPolicyReader policy = new(Path.Combine(_root, "managed-settings.json"), static () => null, static () => null);
            LiveDirectorySwitch switcher = new(
                new AccountFiles(
                    store,
                    folders,
                    new ClaudeStateFile(_stateFilePath),
                    new SharedStoreSlots(profilesRoot, enabled: false, _gate, runner, NullLogger<SharedStoreSlots>.Instance),
                    new RecoveryFiles(options.AppDataDirectory, new ParkedCredentials(store, folders), _quota, NullLogger<RecoveryFiles>.Instance, TimeProvider.System)),
                new SwitchGuards(_gate, runner, policy, _quota, options, TimeProvider.System),
                new SwitchJournal(_appData),
                _cli,
                _log);

            Result<SwitchOutcome, SwitchRefusal> result = await switcher.SwitchToAsync(Email("b@example.com"), Token);

            result.IsFailure.ShouldBeTrue();
            result.Error.ShouldBe(SwitchRefusal.TargetIsLiveDirectory);
        }
        finally
        {
            if (Directory.Exists(localRoot))
            {
                Directory.Delete(localRoot, recursive: true);
            }
        }
    }
}
