using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

public sealed record SwitchPlanningInput(
    LiveAccountState Live,
    ParkedProfile Target,
    CredentialPair? LiveCredentials,
    CredentialPair? TargetCredentials,
    ManagedLoginPolicy Policy,
    bool JournalOpen,
    AccountEmail? LiveFingerprintOwner,
    string ProfilesRoot,
    DateTimeOffset Now,
    bool TargetHasRecoveryFile = false,
    SlotState TargetSlot = SlotState.Parked,
    bool OutgoingSlotInTransit = false,
    bool OutgoingSlotHoldsPair = false,
    bool TargetLoginDead = false,
    string? OutgoingFolderPathOverride = null,
    bool CaseInsensitivePaths = false);
