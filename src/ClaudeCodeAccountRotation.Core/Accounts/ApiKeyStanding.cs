using ClaudeCodeAccountRotation.Core.Ports;

namespace ClaudeCodeAccountRotation.Core.Accounts;

public enum ApiKeyWarning
{
    Archived,
    Inactive,
    Expired,

    ExpiresSoon,
}

public static class ApiKeyStanding
{
    public static readonly TimeSpan ExpiryWarning = TimeSpan.FromDays(30);

    public static ApiKeyWarning? Of(ListedApiKey key, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.Status switch
        {
            "archived" => ApiKeyWarning.Archived,
            "inactive" => ApiKeyWarning.Inactive,
            "expired" => ApiKeyWarning.Expired,
            _ when key.ExpiresAt is DateTimeOffset expiresAt && expiresAt <= now => ApiKeyWarning.Expired,
            _ when key.ExpiresAt is DateTimeOffset expiresAt && expiresAt - now <= ExpiryWarning => ApiKeyWarning.ExpiresSoon,
            _ => null,
        };
    }
}
