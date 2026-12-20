using ClaudeCodeAccountRotation.Core.Identity;

namespace ClaudeCodeAccountRotation.Core.Switching;

/// <summary>
/// Everything the planner consults, gathered by the App immediately before
/// planning. <paramref name="LiveFingerprintOwner"/> is the account the tool
/// last recorded as holding the live pair's lineage (null when unknown);
/// <paramref name="JournalOpen"/> is true while any credential is unaccounted
/// for: an earlier switch still unreconciled, a quarantined duplicate lineage,
/// or a credential-bearing temporary a crashed write left where it lies.
/// <para>
/// <paramref name="TargetHasRecoveryFile"/> says a refresh already rotated the
/// target's pair and could not write it back, so the rotated pair is parked in
/// the recovery directory and the file still in the folder is dead. It is read
/// under the mutation gate, like every other input here, and it trails the
/// record with a default so the construction sites that know nothing about
/// refreshes compile unchanged.
/// </para>
/// <para>
/// <paramref name="TargetSlot"/> is the target account's slot in the store the
/// two sides of a machine share, as <see cref="SlotStateRule.Resolve"/> reads
/// it. It trails the record and defaults to <see cref="SlotState.Parked"/>, the
/// one value neither of the side guards below refuses, so the construction
/// sites that know nothing about sides compile and behave unchanged.
/// </para>
/// <para>
/// <paramref name="OutgoingSlotInTransit"/> is the other half of design 9.5's
/// <see cref="SwitchRefusal.SlotInTransit"/>: a file for the account this
/// switch would park already sits in a side's mailbox. It is a flag rather
/// than a second <see cref="SlotState"/> because the outgoing account's slot
/// is empty by definition — its pair is live here — so the only thing the
/// planner can learn about it is whether a hand-off has already claimed it.
/// </para>
/// <para>
/// <paramref name="OutgoingSlotHoldsPair"/> says that definition does not hold
/// and the App cannot make it hold: a credential file sits in the slot of the
/// account this switch would park, and it is not an older family the switch
/// can set aside. A login made in the CLI itself puts an account there, live
/// with one family while its slot keeps another.
/// </para>
/// <para>
/// <paramref name="TargetLoginDead"/> says the token endpoint refused the
/// target pair's refresh token, so its login is dead whatever its recorded
/// expiry says, and moving it to live would hand the CLI a login it cannot use.
/// </para>
/// </summary>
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
    string? OutgoingFolderPathOverride = null);
