using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Adapters.Platform;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Switching;

internal sealed record AccountFiles(
    ICredentialPairStore Pairs,
    ProfileFolderStore Profiles,
    ClaudeStateFile StateFile,
    SharedStoreSlots Slots,
    RecoveryFiles Recovery);

internal sealed record SwitchGuards(
    CredentialMutationGate Gate,
    ILoginSessionRunner Logins,
    ManagedLoginPolicyReader PolicyReader,
    QuotaState Quota,
    SwitchOptions Options,
    TimeProvider Clock,
    CliLogoutMonitor? CliLogout = null);

internal sealed record WslSwitchJournals(WslSwitchJournal HandOff, SwitchJournal Windows);

internal sealed record WslHandOffServices(PeerRegistry Peers, FileSystemCredentialPairStore Pairs, WslSwitchJournals Journals);
