using ClaudeCodeAccountRotation.App.Adapters.Process;
using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;

namespace ClaudeCodeAccountRotation.App.Accounts;

/// <summary>What the store holds: the catalog last read, when, and the last read's failure.</summary>
internal sealed record LaneCatalogSnapshot(LaneCatalog? Catalog, DateTimeOffset? ReadAt, string? Error);

/// <summary>
/// The keyed test a write uses, and the refusal for any API key half when the
/// catalog's last read failed and an older catalog answered in its place.
/// </summary>
internal sealed record WriteKeying(Func<CiRole, bool> IsKeyed, string? KeyHalfRefusal);

/// <summary>
/// The lane catalog <c>laneCatalog</c> names, read through <c>gh api</c> on
/// a refresh or by a write that needs it once the held one is older than
/// <see cref="Freshness"/>. It decides which roles are keyed: the catalog when
/// one is configured, <see cref="CiRole.Keyed"/> when none is, and never one
/// of the configured <c>extraTokenSecrets</c>, which take a token only. A write
/// that sends an API key half never guesses past a catalog it could not read;
/// a token alone may go by the last catalog that was read.
/// </summary>
internal sealed class LaneCatalogStore(ClaudeCodeAccountRotationConfiguration configuration, IGhApiReader reader, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim _read = new(1, 1);
    private LaneCatalogSnapshot _snapshot = new(null, null, null);

    public LaneCatalogSource? Source => configuration.LaneCatalog;

    public LaneCatalogSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <summary>
    /// Whether a role is keyed by what is held now, for the page: never a read.
    /// A catalog not read yet leaves <see cref="CiRole.Keyed"/> in charge.
    /// </summary>
    public bool IsKeyedNow(CiRole role) => KeyedBy(Snapshot.Catalog)(role);

    /// <summary>Whether <paramref name="role"/> is one of the configured extra token secrets, in any organization.</summary>
    public bool IsExtra(CiRole role)
    {
        ArgumentNullException.ThrowIfNull(role);
        return role.Scope == CiSecretScope.Organization
            && (configuration.ExtraTokenSecrets ?? []).Contains(role.TokenSecretName, StringComparer.OrdinalIgnoreCase);
    }

    public bool IsListed(CiRole role, LaneCatalog? catalog)
    {
        ArgumentNullException.ThrowIfNull(role);
        if (catalog is null)
        {
            return true;
        }

        bool inOrganization = string.Equals(role.Owner, catalog.Organization, StringComparison.OrdinalIgnoreCase);
        return inOrganization
            && (IsExtra(role)
                || (role.TokenSecretOverride is null && catalog.Lists(role)));
    }

    /// <summary>The extra token secrets as roles in <paramref name="catalog"/>'s organization, in configured order.</summary>
    public IReadOnlyList<CiRole> ExtraRoles(LaneCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return [.. (configuration.ExtraTokenSecrets ?? [])
            .Select(name => CiRole.FromTokenSecret(new CiTokenSecret(name, CiSecretScope.Organization, catalog.Organization)))
            .Distinct()];
    }

    /// <summary>How old a held catalog may be before a write that needs it reads it again.</summary>
    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(10);

    /// <summary>
    /// The keyed test a write that sends an API key half uses: the catalog,
    /// read again first when none is held or it is older than
    /// <see cref="Freshness"/>, or <see cref="CiRole.Keyed"/> when none is
    /// configured. A catalog whose last read failed is the failure.
    /// </summary>
    public async Task<Result<Func<CiRole, bool>, string>> KeyedForWriteAsync(CancellationToken cancellationToken)
    {
        Result<WriteKeying, string> keying = await KeyingForWriteAsync(cancellationToken);
        if (keying.IsFailure)
        {
            return Result<Func<CiRole, bool>, string>.Failure(keying.Error);
        }

        return keying.Value.KeyHalfRefusal is string refused
            ? Result<Func<CiRole, bool>, string>.Failure(refused)
            : Result<Func<CiRole, bool>, string>.Success(keying.Value.IsKeyed);
    }

    /// <summary>
    /// The keyed test for a write that may send a token alone: like
    /// <see cref="KeyedForWriteAsync"/>, except that a failed read with an
    /// older catalog held answers from that catalog and carries the refusal
    /// for any API key half. With no catalog ever read, a failed read is the failure.
    /// </summary>
    public async Task<Result<WriteKeying, string>> KeyingForWriteAsync(CancellationToken cancellationToken)
    {
        if (Source is not LaneCatalogSource source)
        {
            return Result<WriteKeying, string>.Success(new WriteKeying(KeyedBy(null), null));
        }

        LaneCatalogSnapshot held = Snapshot;
        if (!IsFresh(held))
        {
            await _read.WaitAsync(cancellationToken);
            try
            {
                held = Snapshot;
                if (!IsFresh(held))
                {
                    await ReadHeldAsync(source, cancellationToken);
                    held = Snapshot;
                }
            }
            finally
            {
                _read.Release();
            }
        }

        if (held.Catalog is not LaneCatalog catalog)
        {
            return Result<WriteKeying, string>.Failure("the lane catalog says which roles are keyed, and it could not be read: " + held.Error);
        }

        string? refusal = held.Error is string failed
            ? "the lane catalog says which roles are keyed, and its last read failed: " + failed + ". Load it again once that is fixed."
            : null;
        return Result<WriteKeying, string>.Success(new WriteKeying(KeyedBy(catalog), refusal));
    }

    /// <summary>Reads the catalog again, one read at a time, and holds what it got.</summary>
    public async Task<Result<LaneCatalog, string>> RefreshAsync(CancellationToken cancellationToken)
    {
        if (Source is not LaneCatalogSource source)
        {
            return Result<LaneCatalog, string>.Failure("no laneCatalog is configured");
        }

        await _read.WaitAsync(cancellationToken);
        try
        {
            return await ReadHeldAsync(source, cancellationToken);
        }
        finally
        {
            _read.Release();
        }
    }

    public void Dispose() => _read.Dispose();

    /// <summary>Whether a held catalog was read successfully less than <see cref="Freshness"/> ago; its last read failing does not make it stale.</summary>
    private bool IsFresh(LaneCatalogSnapshot held) =>
        held is { Catalog: not null, ReadAt: DateTimeOffset readAt } && clock.GetUtcNow() - readAt < Freshness;

    /// <summary>One read, under <see cref="_read"/>: a success replaces what is held, a failure keeps it and records why.</summary>
    private async Task<Result<LaneCatalog, string>> ReadHeldAsync(LaneCatalogSource source, CancellationToken cancellationToken)
    {
        Result<LaneCatalog, GhApiFailure> read = await reader.ReadLaneCatalogAsync(source, cancellationToken);
        LaneCatalogSnapshot held = Snapshot;
        Volatile.Write(ref _snapshot, read.IsSuccess
            ? new LaneCatalogSnapshot(read.Value, clock.GetUtcNow(), null)
            : held with { Error = read.Error.Message });
        return read.IsSuccess
            ? Result<LaneCatalog, string>.Success(read.Value)
            : Result<LaneCatalog, string>.Failure(read.Error.Message);
    }

    /// <summary>The catalog's answer for a role it speaks for, else <see cref="CiRole.Keyed"/>; never an extra token secret.</summary>
    private Func<CiRole, bool> KeyedBy(LaneCatalog? catalog) => role => !IsExtra(role) && (catalog?.IsKeyed(role) ?? role.Keyed);
}
