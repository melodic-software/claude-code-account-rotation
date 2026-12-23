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

        CredentialPair? pair = await TryReadParkedAsync(slotPath, context, cancellationToken);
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

    public static async Task<CredentialPair?> TryReadParkedAsync(
        string slotPath,
        SelectionContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            return await context.Pairs.ReadParkedAsync(slotPath, cancellationToken);
        }
        catch (Exception exception) when (exception is InvalidDataException or System.Text.Json.JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
