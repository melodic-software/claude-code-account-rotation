using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.Core.Fleet;

/// <summary>
/// One account slot checked out from the primary store into an edge machine's
/// local travel reserve for offline continuity.
/// </summary>
public sealed record TravelReserveLease(
    AccountEmail Email,
    MachineId HolderMachine,
    RefreshTokenFingerprint Fingerprint,
    DateTimeOffset CheckedOutAt)
{
    /// <summary>
    /// Converts this lease into the canonical <see cref="HolderRecord"/> stored
    /// in the primary slot so parked quota refresh skips it automatically.
    /// </summary>
    public HolderRecord ToHolderRecord() =>
        new(TravelReserveRules.ReserveSide, Fingerprint, CheckedOutAt, HolderMachine);
}
