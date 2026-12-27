using ClaudeCodeAccountRotation.Core;
using ClaudeCodeAccountRotation.Core.Accounts;
using ClaudeCodeAccountRotation.Core.Configuration;
using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.App.Accounts;

internal sealed record LaneCatalogSnapshot(LaneCatalog? Catalog, DateTimeOffset? ReadAt, string? Error);

internal sealed record WriteKeying(Func<CiRole, bool> IsKeyed, string? KeyHalfRefusal);

internal sealed class LaneCatalogStore(ClaudeCodeAccountRotationConfiguration configuration, IGhApiReader reader, TimeProvider clock) : IDisposable
{
    private readonly SemaphoreSlim _read = new(1, 1);
    private LaneCatalogSnapshot _snapshot = new(null, null, null);

    public LaneCatalogSource? Source => configuration.LaneCatalog;

    public LaneCatalogSnapshot Snapshot => Volatile.Read(ref _snapshot);

    public bool IsKeyedNow(CiRole role) => KeyedBy(Snapshot.Catalog)(role);

    public IReadOnlyList<string>? TokenOnlyPrefixes(LaneCatalog? catalog)
    {
        if (catalog is LaneCatalog loaded)
        {
            return
            [
                .. loaded.Roles
                    .Where(role => loaded.IsKeyed(new CiRole(role.Prefix, CiSecretScope.Organization, loaded.Organization)) == false)
                    .Select(static role => role.Prefix)
                    .Order(StringComparer.Ordinal),
            ];
        }

        if (configuration.TokenOnlyRolePrefixes is null)
        {
            return null;
        }

        return
        [
            .. configuration.TokenOnlyRolePrefixes
                .Where(static prefix => !string.IsNullOrWhiteSpace(prefix))
                .Select(static prefix => prefix.Trim().ToUpperInvariant())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.Ordinal),
        ];
    }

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

    public IReadOnlyList<CiRole> ExtraRoles(LaneCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return [.. (configuration.ExtraTokenSecrets ?? [])
            .Select(name => CiRole.FromTokenSecret(new CiTokenSecret(name, CiSecretScope.Organization, catalog.Organization)))
            .Distinct()];
    }

    public static readonly TimeSpan Freshness = TimeSpan.FromMinutes(10);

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

    private bool IsFresh(LaneCatalogSnapshot held) =>
        held is { Catalog: not null, ReadAt: DateTimeOffset readAt } && clock.GetUtcNow() - readAt < Freshness;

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

    private Func<CiRole, bool> KeyedBy(LaneCatalog? catalog) =>
        role => !IsExtra(role) && (catalog?.IsKeyed(role) ?? role.IsKeyed(configuration.TokenOnlyRolePrefixes));
}
