using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota.State;
using ClaudeCodeAccountRotation.App.Switching;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed record CiSecretServices(
    RosterFile RosterFile,
    QuotaState Quota,
    LaneCatalogStore LaneCatalog,
    ISecretStore Store,
    IGhApiReader Reader,
    ICiSecretWriter Writer,
    AssignJobs AssignJobs,
    FleetHolderReader Holders,
    KeyCreditMarks Marks,
    TimeProvider Clock);
