namespace ClaudeCodeAccountRotation.Core.Switching;

public enum SwitchRefusal
{
    TargetIsLiveDirectory,
    TargetHasNoCredentials,
    TargetHasNoAccountBlock,
    AlreadyOnTarget,
    SharesLiveRefreshToken,
    RefreshLockPresent,

    TargetStrandedInRecovery,
    TargetLoginExpired,
    SwitchingBlockedByManagedPolicy,
    ManagedPolicyUnreadable,
    LiveIdentityUnverified,

    HeldByOtherSide,

    SlotInTransit,

    OutgoingSlotHoldsPair,

    SideOffline,

    ExportNotVerified,

    ForeignFamily,

    PeerDidNotImport,

    NothingToRelease,

    MutationInProgress,

    RefreshInProgress,
    LoginInProgress,

    CliLoggedOut,

    SideLoggedInAgain,

    LiveNameStale,

    SideLiveAccountAmbiguous,

    LoginRetryNotSent,

    NoFreeSessionFamily,

    AbortNotConfirmed,

    CommitNotConfirmed,
}
