namespace ClaudeCodeAccountRotation.Core.Accounts;

public sealed record CiRole(string Prefix, CiSecretScope Scope, string Owner, string? TokenSecretOverride = null)
{
    public const string TokenSuffix = CiTokenSecret.DefaultName;

    public const string KeySuffix = "CLAUDE_API_KEY";

    public const string LegacyName = "legacy (review lanes)";

    private static readonly HashSet<string> _tokenOnlyPrefixes =
        new(["REVIEWS", "REVIEWS_SECURITY", "ISSUE_LANE"], StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<string> TokenOnlyPrefixes { get; } = [.. _tokenOnlyPrefixes.Order(StringComparer.Ordinal)];

    public bool HasKeyHalf => TokenSecretOverride is null && Prefix.Length > 0;

    public bool Keyed => HasKeyHalf && !_tokenOnlyPrefixes.Contains(Prefix);

    public string TokenSecretName => TokenSecretOverride ?? (Prefix.Length == 0 ? TokenSuffix : Prefix + "_" + TokenSuffix);

    public string? KeySecretName => HasKeyHalf ? Prefix + "_" + KeySuffix : null;

    public string Name => TokenSecretOverride ?? (Prefix.Length == 0 ? LegacyName : Prefix);

    public CiTokenSecret TokenSecret => new(TokenSecretName, Scope, Owner);

    public CiTokenSecret? KeySecret => KeySecretName is string name ? new CiTokenSecret(name, Scope, Owner) : null;

    public static CiRole FromTokenSecret(CiTokenSecret secret)
    {
        ArgumentNullException.ThrowIfNull(secret);
        if (string.Equals(secret.Name, TokenSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return new CiRole(string.Empty, secret.Scope, secret.Owner);
        }

        const string separated = "_" + TokenSuffix;
        return secret.Name.Length > separated.Length && secret.Name.EndsWith(separated, StringComparison.OrdinalIgnoreCase)
            ? new CiRole(secret.Name[..^separated.Length], secret.Scope, secret.Owner)
            : new CiRole(string.Empty, secret.Scope, secret.Owner, secret.Name);
    }

    public static Result<CiRole, string> Parse(string? prefix, string? tokenSecret, string? repository, string? organization)
    {
        string name = tokenSecret ?? ((prefix ?? string.Empty).Trim() is { Length: > 0 } trimmed ? trimmed + "_" + TokenSuffix : TokenSuffix);
        Result<CiTokenSecret, string> secret = CiTokenSecret.Parse(name, repository, organization);
        if (secret.IsFailure)
        {
            return Result<CiRole, string>.Failure(secret.Error);
        }

        CiRole role = FromTokenSecret(secret.Value);
        return role.KeySecretName is string key && CiTokenSecret.Parse(key, repository, organization).IsFailure
            ? Result<CiRole, string>.Failure("the key secret " + key + " would be longer than GitHub allows")
            : Result<CiRole, string>.Success(role);
    }

    // Secret names ignore case: https://docs.github.com/en/actions/reference/security/secrets#naming-your-secrets
    public bool Equals(CiRole? other) =>
        other is not null
        && Scope == other.Scope
        && string.Equals(Prefix, other.Prefix, StringComparison.OrdinalIgnoreCase)
        && string.Equals(Owner, other.Owner, StringComparison.OrdinalIgnoreCase)
        && string.Equals(TokenSecretOverride, other.TokenSecretOverride, StringComparison.OrdinalIgnoreCase);

    public override int GetHashCode() => HashCode.Combine(
        Scope,
        StringComparer.OrdinalIgnoreCase.GetHashCode(Prefix),
        StringComparer.OrdinalIgnoreCase.GetHashCode(Owner),
        TokenSecretOverride is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(TokenSecretOverride));

    public override string ToString() => Name + (Scope == CiSecretScope.Repository ? " in " : " in org ") + Owner;
}
