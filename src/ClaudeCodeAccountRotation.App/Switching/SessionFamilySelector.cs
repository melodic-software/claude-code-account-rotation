using ClaudeCodeAccountRotation.App.Adapters.FileSystem;
using ClaudeCodeAccountRotation.App.Quota;
using ClaudeCodeAccountRotation.Core.Identity;
using ClaudeCodeAccountRotation.Core.Ports;
using ClaudeCodeAccountRotation.Core.Switching;

namespace ClaudeCodeAccountRotation.App.Switching;

/// <summary>
/// Selects a free parked session family slot for an incoming switch target,
/// preferring <see cref="SessionFamilyId.Default"/> when parked and usable, then
/// the lowest-ordered usable secondary family, and falling back to the first
/// parked family so the caller surfaces the exact refusal (expired, recovery,
/// login in progress) rather than hiding it.
/// </summary>
internal static class SessionFamilySelector
{
    internal sealed record SelectionContext(
        ICredentialPairStore Pairs,
        RecoveryFiles Recovery,
        ILoginSessionRunner Logins,
        QuotaState Quota,
        DateTimeOffset Now);

    internal sealed record PullContext(
        SelectionContext Selection,
        SessionFamilyStore Families,
        IReadOnlySet<RefreshTokenFingerprint> LiveFingerprints);

    public static async Task<SessionFamilySlotDetail?> PickParkedAsync(
        AccountEmail account,
        IReadOnlyList<SessionFamilySlotDetail> slots,
        SelectionContext context,
        CancellationToken cancellationToken)
    {
        SessionFamilySlotDetail? fallback = null;
        foreach (SessionFamilySlotDetail slot in slots)
        {
            if (slot.EffectiveState != SlotState.Parked || !slot.HasCredentials)
            {
                continue;
            }

            fallback ??= slot;
            if (await IsUsableParkedAsync(account, slot.SlotPath, context, cancellationToken))
            {
                return slot;
            }
        }

        return fallback;
    }

    public static async Task<bool> IsUsableParkedAsync(
        AccountEmail account,
        string slotPath,
        SelectionContext context,
        CancellationToken cancellationToken)
    {
        if (context.Recovery.HasRecoveryFor(slotPath) || context.Logins.IsRunningAgainst(slotPath))
        {
            return false;
        }

        CredentialPair? pair = await context.Pairs.TryReadParkedAsync(slotPath, cancellationToken);
        if (pair is null)
        {
            return false;
        }

        if (pair.LoginExpiresAt is DateTimeOffset expiresAt && expiresAt <= context.Now)
        {
            return false;
        }

        return !context.Quota.IsLoginDead(account, pair.Fingerprint, context.Now);
    }

    public static async Task<CredentialPair?> TryReadPullableAsync(
        AccountEmail account,
        SessionFamilySlotDetail slot,
        PullContext context,
        CancellationToken cancellationToken)
    {
        if (slot.EffectiveState != SlotState.Parked
            || !slot.HasCredentials
            || slot.HeldBy is not null
            || slot.Returning
            || context.Families.HasTransitFile(slot.SlotPath)
            || await HolderRecordFile.ReadAsync(slot.SlotPath, cancellationToken) is not null)
        {
            return null;
        }

        CredentialPair? pair = await context.Selection.Pairs.TryReadParkedAsync(slot.SlotPath, cancellationToken);
        return pair is not null
            && !context.LiveFingerprints.Contains(pair.Fingerprint)
            && await IsUsableParkedAsync(account, slot.SlotPath, context.Selection, cancellationToken)
                ? pair
                : null;
    }
}
